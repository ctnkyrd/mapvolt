using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Mapvolt.Host.Tests;

/// <summary>The limit for unsent bytes, on real sockets of the loopback address.</summary>
public sealed class ListenSocketTests
{
    private static readonly IPEndPoint _anyPort = new(IPAddress.Loopback, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_connection_inherits_the_limit()
    {
        Assert.SkipUnless(ListenSocket.UnsentOption is not null, "This system has no limit for unsent bytes.");
        using var listen = ListenSocket.Create(_anyPort, NullLogger.Instance);
        var (accepted, client) = await ConnectAsync(listen);
        using (accepted)
        using (client)
        {
            var value = new byte[4];
            accepted.GetRawSocketOption(6, ListenSocket.UnsentOption!.Value, value);

            Assert.Equal(ListenSocket.MostUnsent, BitConverter.ToInt32(value));
        }
    }

    /// <summary>
    /// What the rule for slow clients needs: while a client reads, the server may write again after a small step, not
    /// after a third of megabytes. Counted in bytes, so the speed of the machine does not matter.
    /// </summary>
    [Fact]
    public async Task A_client_that_reads_wakes_the_server_in_small_steps()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The large steps are those of the send buffer of Linux.");
        await using var host = await RunningHost.StartAsync();
        var sockets = host.Services.GetRequiredService<IOptions<SocketTransportOptions>>().Value;
        using var listen = sockets.CreateBoundListenSocket(_anyPort);
        var (accepted, client) = await ConnectAsync(listen);
        using (accepted)
        using (client)
        {
            accepted.Blocking = false;
            var piece = new byte[32 * 1024];
            var read = new byte[4 * 1024];
            List<int> steps = [];
            for (var step = 0; step < 20; step++)
            {
                Fill(accepted, piece);
                var taken = 0;
                while (!accepted.Poll(2_000, SelectMode.SelectWrite))
                {
                    taken += await client.ReceiveAsync(read, Ct);
                }
                steps.Add(taken);
            }

            // A client at the least rate, 8,000 bytes per second, takes 240,000 in the 30 s it may stand still.
            Assert.InRange(steps.Max(), 1, 240_000);
        }
    }

    [Fact]
    public async Task A_system_that_refuses_the_limit_gets_a_warning_and_a_socket_that_works()
    {
        var log = new Lines();

        using var listen = ListenSocket.Create(_anyPort, option: 9999, log);

        Assert.Equal(LogLevel.Warning, Assert.Single(log.Levels));
        var (accepted, client) = await ConnectAsync(listen);
        accepted.Dispose();
        client.Dispose();
    }

    [Fact]
    public async Task A_system_without_the_limit_gets_a_socket_that_works()
    {
        var log = new Lines();

        using var listen = ListenSocket.Create(_anyPort, option: null, log);

        Assert.Empty(log.Levels);
        var (accepted, client) = await ConnectAsync(listen);
        accepted.Dispose();
        client.Dispose();
    }

    private static void Fill(Socket socket, byte[] piece)
    {
        while (true)
        {
            socket.Send(piece, SocketFlags.None, out var error);
            if (error == SocketError.WouldBlock)
            {
                return;
            }
            Assert.Equal(SocketError.Success, error);
        }
    }

    private static async Task<(Socket Accepted, Socket Client)> ConnectAsync(Socket listen)
    {
        listen.Listen();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listen.LocalEndPoint!, Ct);
        return (await listen.AcceptAsync(Ct), client);
    }

    private sealed class Lines : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Levels.Add(logLevel);
    }
}
