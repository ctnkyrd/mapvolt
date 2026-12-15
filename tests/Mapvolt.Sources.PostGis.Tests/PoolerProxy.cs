using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A TCP proxy that treats the start parameter <c>options</c> as PgBouncer 1.25 does. Strict, the default of
/// PgBouncer: it refuses the connection with 08P01. Ignoring, as with <c>ignore_startup_parameters = options</c>: it
/// drops the parameter without a word and passes everything else on.
/// </summary>
internal sealed class PoolerProxy : IDisposable
{
    private const int SslRequest = 80877103;
    private const int GssRequest = 80877104;
    private const int CancelRequest = 80877102;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly NpgsqlConnectionStringBuilder _target;
    private readonly bool _strict;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Socket> _sockets = [];
    private readonly Lock _gate = new();
    private int _accepted;

    public PoolerProxy(string targetConnection, bool strict)
    {
        _target = new NpgsqlConnectionStringBuilder(targetConnection);
        _strict = strict;
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>The connection text of the test database, pointed at this proxy, without TLS.</summary>
    public string ConnectionString =>
        new NpgsqlConnectionStringBuilder(_target.ConnectionString)
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
            SslMode = SslMode.Disable,
        }.ConnectionString;

    /// <summary>Physical connections that the clients opened, cancel requests included.</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        lock (_gate)
        {
            foreach (var socket in _sockets)
            {
                socket.Dispose();
            }
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptSocketAsync(_stop.Token);
                Interlocked.Increment(ref _accepted);
                _ = ServeAsync(client);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    private async Task ServeAsync(Socket client)
    {
        var server = new Socket(SocketType.Stream, ProtocolType.Tcp);
        lock (_gate)
        {
            _sockets.Add(client);
            _sockets.Add(server);
        }

        try
        {
            var start = await ReadStartAsync(client);
            if (start is null)
            {
                return;
            }

            var (code, pairs, raw) = start.Value;
            if (code != CancelRequest && pairs.Any(p => p.Key == "options"))
            {
                if (_strict)
                {
                    await client.SendAsync(Refusal(), _stop.Token);
                    return;
                }

                raw = Startup(code, pairs.Where(p => p.Key != "options"));
            }

            await server.ConnectAsync(new IPEndPoint(IPAddress.Loopback, _target.Port), _stop.Token);
            await server.SendAsync(raw, _stop.Token);
            await Task.WhenAny(Pump(client, server), Pump(server, client));
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // One side went away.
        }
        finally
        {
            client.Dispose();
            server.Dispose();
        }
    }

    /// <summary>The first message that is not a request for TLS or GSS, which are answered with N.</summary>
    private async Task<(int Code, List<KeyValuePair<string, string>> Pairs, byte[] Raw)?> ReadStartAsync(Socket client)
    {
        while (true)
        {
            var head = new byte[4];
            if (!await ReadExactlyAsync(client, head))
            {
                return null;
            }

            var raw = new byte[BinaryPrimitives.ReadInt32BigEndian(head)];
            head.CopyTo(raw, 0);
            if (raw.Length < 8 || !await ReadExactlyAsync(client, raw.AsMemory(4)))
            {
                return null;
            }

            var code = BinaryPrimitives.ReadInt32BigEndian(raw.AsSpan(4));
            if (code is SslRequest or GssRequest)
            {
                await client.SendAsync("N"u8.ToArray(), _stop.Token);
                continue;
            }

            var pairs = new List<KeyValuePair<string, string>>();
            if (code != CancelRequest)
            {
                var words = Encoding.UTF8.GetString(raw, 8, raw.Length - 8).Split('\0');
                for (var i = 0; i + 1 < words.Length && words[i].Length > 0; i += 2)
                {
                    pairs.Add(new(words[i], words[i + 1]));
                }
            }

            return (code, pairs, raw);
        }
    }

    private static byte[] Startup(int code, IEnumerable<KeyValuePair<string, string>> pairs)
    {
        var body = Encoding.UTF8.GetBytes(string.Concat(pairs.Select(p => $"{p.Key}\0{p.Value}\0")) + "\0");
        var raw = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(raw, raw.Length);
        BinaryPrimitives.WriteInt32BigEndian(raw.AsSpan(4), code);
        body.CopyTo(raw, 8);
        return raw;
    }

    /// <summary>The ErrorResponse that PgBouncer sends, with its text.</summary>
    private static byte[] Refusal()
    {
        var fields = Encoding.UTF8.GetBytes(
            "SFATAL\0VFATAL\0C08P01\0Munsupported startup parameter in options: statement_timeout\0\0"
        );
        var raw = new byte[5 + fields.Length];
        raw[0] = (byte)'E';
        BinaryPrimitives.WriteInt32BigEndian(raw.AsSpan(1), 4 + fields.Length);
        fields.CopyTo(raw, 5);
        return raw;
    }

    private async Task<bool> ReadExactlyAsync(Socket socket, Memory<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            var read = await socket.ReceiveAsync(buffer, _stop.Token);
            if (read == 0)
            {
                return false;
            }

            buffer = buffer[read..];
        }

        return true;
    }

    private async Task Pump(Socket from, Socket to)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await from.ReceiveAsync(buffer, _stop.Token);
                if (read == 0)
                {
                    return;
                }

                await to.SendAsync(buffer.AsMemory(0, read), _stop.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The other side closed, or the test is over.
        }
    }
}
