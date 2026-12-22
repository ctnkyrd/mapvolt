using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A TCP proxy that answers instead of the test database where a rule says so. The rule gets the number of the
/// connection, from 1, and what the client sent: <see cref="Start"/> for a new connection, then all text up to the
/// point where the client waits. It gives null, and the database answers, or a SQLSTATE, or <see cref="Held"/>.
/// </summary>
internal sealed class FaultProxy : IDisposable
{
    public const string Start = "a new connection";

    /// <summary>The client hears nothing until the first table has its result, and then the answer of the database.</summary>
    public const string Held = "held";
    private const int CancelRequest = 80877102;
    private const int TlsRequest = 80877103;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly NpgsqlConnectionStringBuilder _target = new(TestDatabase.ConnectionString());
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<int, string, string?> _rule;
    private int _connections;

    public FaultProxy(Func<int, string, string?> rule)
    {
        _rule = rule;
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>With TLS, the proxy agrees to it and then refuses the handshake.</summary>
    public string ConnectionString(SslMode mode = SslMode.Disable) =>
        new NpgsqlConnectionStringBuilder(_target.ConnectionString)
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
            SslMode = mode,
        }.ConnectionString;

    public Task Released => _released.Task;

    public void OnProgress(int done, int total) => _ = done > 0 && _released.TrySetResult();

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }

    /// <summary>This and each connection end with an error that nobody reads: one side went away, or the test is over.</summary>
    private async Task AcceptAsync()
    {
        while (true)
        {
            _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
    }

    private async Task<string?> AskAsync(int connection, string sent)
    {
        var answer = _rule(connection, sent);
        await (answer == Held ? Released.WaitAsync(_stop.Token) : Task.CompletedTask);
        return answer == Held ? null : answer;
    }

    private async Task ServeAsync(TcpClient accepted)
    {
        using var client = accepted;
        using var database = new TcpClient();
        var from = client.GetStream();
        var start = new byte[8];
        await from.ReadExactlyAsync(start, _stop.Token);
        var code = BinaryPrimitives.ReadInt32BigEndian(start.AsSpan(4));
        if (code == TlsRequest)
        {
            await from.WriteAsync("S"u8.ToArray(), _stop.Token);
            var head = new byte[5];
            await from.ReadExactlyAsync(head, _stop.Token);
            // Bytes that nobody read would turn the close into a reset, and the client would not see the alert.
            await from.ReadExactlyAsync(new byte[BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(3))], _stop.Token);
            await from.WriteAsync(new byte[] { 21, 3, 3, 0, 2, 2, 40 }, _stop.Token); // alert: handshake failure
        }

        if (code is TlsRequest or CancelRequest)
        {
            return;
        }

        var rest = new byte[BinaryPrimitives.ReadInt32BigEndian(start) - start.Length];
        await from.ReadExactlyAsync(rest, _stop.Token);
        var connection = Interlocked.Increment(ref _connections);
        if (await AskAsync(connection, Start) is { } refusal)
        {
            await from.WriteAsync(Error(refusal, "FATAL"), _stop.Token);
            return;
        }

        await database.ConnectAsync(IPAddress.Loopback, _target.Port, _stop.Token);
        var to = database.GetStream();
        await to.WriteAsync(start.Concat(rest).ToArray(), _stop.Token);
        var answers = to.CopyToAsync(from, _stop.Token);
        while (await ReadAsync(from) is { } sent && !answers.IsCompleted)
        {
            if (await AskAsync(connection, Encoding.UTF8.GetString(sent)) is { } fault)
            {
                await from.WriteAsync(Error(fault, "ERROR"), _stop.Token);
                await from.WriteAsync(new byte[] { (byte)'Z', 0, 0, 0, 5, (byte)'I' }, _stop.Token);
            }
            else
            {
                await to.WriteAsync(sent, _stop.Token);
            }
        }
    }

    /// <summary>All messages up to one that the database answers: Sync, Query or a password. Null: the client left.</summary>
    private async Task<byte[]?> ReadAsync(NetworkStream from)
    {
        var all = new List<byte>();
        var head = new byte[5];
        do
        {
            await from.ReadExactlyAsync(head, _stop.Token);
            var body = new byte[BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(1)) - 4];
            await from.ReadExactlyAsync(body, _stop.Token);
            all.AddRange(head);
            all.AddRange(body);
        } while (!"SQpX".Contains((char)head[0], StringComparison.Ordinal));

        return head[0] == 'X' ? null : [.. all];
    }

    /// <summary>An error of PostgreSQL with some context, as an error inside a function or a remote server has.</summary>
    private static byte[] Error(string state, string severity)
    {
        var fields = Encoding.UTF8.GetBytes(
            $"S{severity}\0V{severity}\0C{state}\0Mhunter2\0Wremote SQL command: SELECT 1\0\0"
        );
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, 4 + fields.Length);
        return [(byte)'E', .. length, .. fields];
    }
}
