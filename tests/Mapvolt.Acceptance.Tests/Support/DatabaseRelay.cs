using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Mapvolt.Acceptance.Tests.Support;

/// <summary>
/// Passes connections on to the test database. A test can cut them, which looks to the server like a database that
/// went away, and can count the connections that carried something.
/// </summary>
public sealed class DatabaseRelay : IAsyncDisposable
{
    // A goodbye of PostgreSQL's protocol has 5 bytes. Anything that asks a question is longer.
    private const int LongerThanGoodbye = 16;

    private readonly string _host;
    private readonly int _port;
    private readonly List<Passage> _passages = [];
    private readonly Lock _gate = new();
    private TcpListener? _listener;
    private Task _accepting = Task.CompletedTask;

    private DatabaseRelay(string target)
    {
        var settings = new NpgsqlConnectionStringBuilder(target);
        (_host, _port) = (settings.Host!, settings.Port);
        // Reserves a port that stays the same when the relay is opened again.
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        (settings.Host, settings.Port) = ("127.0.0.1", Port);
        Variable = $"MAPVOLT_ACCEPTANCE_RELAY_{Port}";
        Environment.SetEnvironmentVariable(Variable, settings.ConnectionString);
    }

    public int Port { get; }

    /// <summary>The environment variable with the connection string that goes through this relay.</summary>
    public string Variable { get; }

    public static DatabaseRelay Closed(TestDatabase database) => new(database.ConnectionString);

    public static DatabaseRelay Opened(TestDatabase database)
    {
        var relay = new DatabaseRelay(database.ConnectionString);
        relay.Open();
        return relay;
    }

    public void Open()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _accepting = AcceptAsync(_listener);
    }

    /// <summary>Ends every connection and refuses new ones.</summary>
    public async Task CutAsync()
    {
        _listener?.Stop();
        await _accepting;
        Passage[] passages;
        lock (_gate)
        {
            passages = [.. _passages];
        }
        foreach (var passage in passages)
        {
            passage.Cut();
        }
        await Task.WhenAll(passages.Select(passage => passage.Finished));
    }

    /// <summary>Bytes sent to the database so far, per connection.</summary>
    public long[] Sent()
    {
        lock (_gate)
        {
            return [.. _passages.Select(passage => passage.Sent)];
        }
    }

    /// <summary>How many connections have carried a question since <paramref name="before"/> was taken.</summary>
    public int UsedSince(long[] before) =>
        Sent().Where((sent, i) => sent - (i < before.Length ? before[i] : 0) > LongerThanGoodbye).Count();

    public async ValueTask DisposeAsync()
    {
        await CutAsync();
        Environment.SetEnvironmentVariable(Variable, null);
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException)
            {
                return; // the listener was stopped
            }
            lock (_gate)
            {
                _passages.Add(new Passage(client, _host, _port));
            }
        }
    }

    private sealed class Passage
    {
        private readonly TcpClient _client;
        private readonly TcpClient _server = new();
        private long _sent;

        public Passage(TcpClient client, string host, int port)
        {
            _client = client;
            Finished = RunAsync(host, port);
        }

        public Task Finished { get; }
        public long Sent => Interlocked.Read(ref _sent);

        public void Cut()
        {
            _client.Close();
            _server.Close();
        }

        private async Task RunAsync(string host, int port)
        {
            try
            {
                (_client.NoDelay, _server.NoDelay) = (true, true);
                await _server.ConnectAsync(host, port);
                var (client, server) = (_client.GetStream(), _server.GetStream());
                var up = PumpAsync(client, server, count: true);
                var down = PumpAsync(server, client, count: false);
                await Task.WhenAny(up, down);
                Cut();
                await Task.WhenAll(up, down);
            }
            catch (Exception error) when (IsClosed(error))
            {
                Cut();
            }
        }

        private async Task PumpAsync(NetworkStream from, NetworkStream to, bool count)
        {
            var buffer = new byte[64 * 1024];
            try
            {
                int read;
                while ((read = await from.ReadAsync(buffer)) > 0)
                {
                    if (count)
                    {
                        Interlocked.Add(ref _sent, read);
                    }
                    await to.WriteAsync(buffer.AsMemory(0, read));
                }
            }
            catch (Exception error) when (IsClosed(error))
            {
                // One side has gone. The caller closes the other one.
            }
        }

        private static bool IsClosed(Exception error) =>
            error is IOException or SocketException or ObjectDisposedException or InvalidOperationException;
    }
}
