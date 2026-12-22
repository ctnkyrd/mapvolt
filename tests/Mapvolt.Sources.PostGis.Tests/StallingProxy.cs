using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A TCP proxy in front of the test database that can go silent like a stopped process: it still accepts
/// connections, and it keeps what it reads, but it passes nothing on until <see cref="Thaw"/>.
/// </summary>
internal sealed class StallingProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly NpgsqlConnectionStringBuilder _target;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Socket> _sockets = [];
    private readonly Lock _gate = new();
    private TaskCompletionSource _thawed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _frozenOnce = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _frozen;
    private string? _freezeOn;
    private long _serverBudget = -1;
    private long _serverBytes;
    private int _live;
    private int _peak;
    private int _accepted;
    private int _systemsAsked;

    public StallingProxy(string targetConnection)
    {
        _target = new NpgsqlConnectionStringBuilder(targetConnection);
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>The connection text of the test database, pointed at this proxy.</summary>
    public string ConnectionString =>
        new NpgsqlConnectionStringBuilder(_target.ConnectionString)
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
        }.ConnectionString;

    /// <summary>Connections of the clients that are open now, the cancel requests included.</summary>
    public int Live => Volatile.Read(ref _live);

    /// <summary>
    /// A schema whose <c>spatial_ref_sys</c> the database reads instead of the one in <c>public</c>. The messages keep
    /// their length, so the name has six letters.
    /// </summary>
    public string? SystemsFrom { get; init; }

    /// <summary>How often a client named <c>spatial_ref_sys</c> in <c>public</c>; counted only with <see cref="SystemsFrom"/>.</summary>
    public int SystemsAsked => Volatile.Read(ref _systemsAsked);

    public int Peak => Volatile.Read(ref _peak);

    public int Accepted => Volatile.Read(ref _accepted);

    /// <summary>Bytes that went from the database to the clients.</summary>
    public long ServerBytes => Interlocked.Read(ref _serverBytes);

    /// <summary>Ends when <see cref="Freeze"/> is called, by a test or by the text that a client sent.</summary>
    public Task Frozen => _frozenOnce.Task;

    /// <summary>From now on nothing passes, on old and on new connections.</summary>
    public void Freeze()
    {
        lock (_gate)
        {
            _frozen = true;
        }

        _frozenOnce.TrySetResult();
    }

    /// <summary>Freezes when a client sends this text, before the bytes that carry it are passed on.</summary>
    public void FreezeWhenClientSends(string text)
    {
        lock (_gate)
        {
            _freezeOn = text;
        }
    }

    /// <summary>Lets this many bytes go to the clients, then freezes.</summary>
    public void FreezeAfterServerBytes(long count)
    {
        lock (_gate)
        {
            _serverBudget = count;
        }
    }

    public void Thaw()
    {
        TaskCompletionSource released;
        lock (_gate)
        {
            (_frozen, _freezeOn, _serverBudget) = (false, null, -1);
            released = _thawed;
            _thawed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        released.TrySetResult();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        Thaw();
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
        client.Blocking = false; // for the peek in ClientLeftAsync; asynchronous calls do not mind
        var server = new Socket(SocketType.Stream, ProtocolType.Tcp);
        lock (_gate)
        {
            _sockets.Add(client);
            _sockets.Add(server);
        }

        var live = Interlocked.Increment(ref _live);
        Interlocked.Increment(ref _accepted);
        InterlockedMax(ref _peak, live);
        try
        {
            await server.ConnectAsync(new IPEndPoint(IPAddress.Loopback, _target.Port), _stop.Token);
            await Task.WhenAny(
                Pump(client, server, toServer: true),
                Pump(server, client, toServer: false),
                ClientLeftAsync(client)
            );
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // One side went away.
        }
        finally
        {
            client.Dispose();
            server.Dispose();
            Interlocked.Decrement(ref _live);
        }
    }

    /// <summary>A frozen proxy does not read, so it would not see that the client closed the connection.</summary>
    private async Task ClientLeftAsync(Socket client)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(20, _stop.Token);
                if (IsClosed(client))
                {
                    return;
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The test is over.
        }
    }

    /// <summary>Looks at the next byte without taking it, so it cannot steal one from the pump.</summary>
    private static bool IsClosed(Socket client)
    {
        var read = client.Receive(new byte[1], 0, 1, SocketFlags.Peek, out var error);
        return error switch
        {
            SocketError.Success => read == 0,
            SocketError.WouldBlock => false,
            _ => true,
        };
    }

    private async Task Pump(Socket from, Socket to, bool toServer)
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

                if (toServer && SystemsFrom is { Length: 6 } schema)
                {
                    var sent = Encoding.Latin1.GetString(buffer, 0, read);
                    foreach (Match name in Regex.Matches(sent, "public(?=\"?\\.\"?spatial_ref_sys)"))
                    {
                        Interlocked.Increment(ref _systemsAsked);
                        Encoding.Latin1.GetBytes(schema, buffer.AsSpan(name.Index));
                    }
                }

                var passed = toServer ? await WaitForClientAsync(buffer, read) : ServerMayPass(read);
                if (!toServer)
                {
                    Interlocked.Add(ref _serverBytes, passed);
                }

                await to.SendAsync(buffer.AsMemory(0, passed), _stop.Token);
                if (passed < read)
                {
                    await WaitUntilThawedAsync();
                    await to.SendAsync(buffer.AsMemory(passed, read - passed), _stop.Token);
                    Interlocked.Add(ref _serverBytes, read - passed);
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The other side closed, or the test is over.
        }
    }

    private async Task<int> WaitForClientAsync(byte[] buffer, int read)
    {
        string? marker;
        lock (_gate)
        {
            marker = _freezeOn;
        }

        if (marker is not null && Encoding.ASCII.GetString(buffer, 0, read).Contains(marker, StringComparison.Ordinal))
        {
            Freeze();
        }

        await WaitUntilThawedAsync();
        return read;
    }

    /// <summary>How many of the bytes may go on now. When the budget ends, the proxy freezes.</summary>
    private int ServerMayPass(int read)
    {
        lock (_gate)
        {
            if (_frozen)
            {
                return 0;
            }

            if (_serverBudget < 0)
            {
                return read;
            }

            var allowed = (int)Math.Min(read, _serverBudget);
            _serverBudget -= allowed;
            _frozen = _serverBudget == 0;
            return allowed;
        }
    }

    private Task WaitUntilThawedAsync()
    {
        lock (_gate)
        {
            return _frozen ? _thawed.Task : Task.CompletedTask;
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (
            value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen
        ) { }
    }
}
