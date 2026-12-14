using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Sources.PostGis;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The log filter against the real driver: a database that refuses the password, and a host that cannot be reached.
/// Whatever the driver puts into its messages, no value of the connection reaches a log line.
/// </summary>
public sealed class DriverMessageTests
{
    private const string Document = """
        version: 1
        limits: { deadline: 3s }
        sources:
          city: { type: postgis, connection: "env:HOST_TEST_DB" }
        layers:
          roads: { source: city, table: osm.roads }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_wrong_password_does_not_reach_the_log_at_any_depth()
    {
        await using var database = FakePostgres.Start();
        var connection =
            $"Host=127.0.0.1;Port={database.Port};Database=secretdb;Username=alice;Password=s3cret-pw;Timeout=3";

        var (raw, logged) = await FailAsync(connection);

        // The test is only worth something if the driver did put the user name into its message.
        Assert.Contains("alice", raw, StringComparison.Ordinal);
        AssertClean(logged, "alice", "s3cret-pw", "secretdb");
    }

    [Fact]
    public async Task An_unreachable_host_does_not_reach_the_log_at_any_depth()
    {
        const string Connection =
            "Host=nowhere.mapvolt-test.invalid;Port=5999;Database=secretdb;Username=bob;Password=hunter2;Timeout=3";

        var (_, logged) = await FailAsync(Connection);

        AssertClean(logged, "nowhere.mapvolt-test.invalid", "hunter2", "secretdb", "bob");
    }

    [Fact]
    public async Task A_closed_port_on_the_loopback_does_not_reach_the_log_at_any_depth()
    {
        const string Connection = "Host=localhost;Port=1;Database=secretdb;Username=carol;Password=pa55word;Timeout=3";

        var (_, logged) = await FailAsync(Connection);

        AssertClean(logged, "pa55word", "secretdb", "carol");
    }

    private static async Task<(string Raw, string Logged)> FailAsync(string connection)
    {
        Environment.SetEnvironmentVariable("HOST_TEST_DB", connection);
        try
        {
            var document = ConfigurationDocument.Parse(Document).Document!;
            await using var sources = new PostGisSources(
                document.Sources,
                ConnectionReference.Resolve,
                new ClosedFormProjection(),
                PostGisLimits.From(document.Server.Limits)
            );

            var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
                await sources.Get("city").InspectAsync(document.Layers[0], Ct)
            );

            var output = new StringWriter();
            using var provider = new LineLoggerProvider(new Secrets([connection]), output);
            provider.CreateLogger("Mapvolt.Test").LogWarning(error, "The source city failed");
            return (Chain(error), output.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOST_TEST_DB", null);
        }
    }

    private static void AssertClean(string logged, params string[] values)
    {
        Assert.Single(logged.TrimEnd().Split('\n'));
        foreach (var value in values)
        {
            Assert.DoesNotContain(value, logged, StringComparison.Ordinal);
        }
    }

    /// <summary>Everything the exception says, to see what the driver put into it.</summary>
    private static string Chain(Exception error)
    {
        var text = new StringBuilder();
        for (var e = error; e is not null; e = e.InnerException)
        {
            text.Append(e.GetType().Name).Append(": ").Append(e.Message).Append(" | ");
        }
        return text.ToString();
    }

    /// <summary>A server that asks for a password and then refuses it, in the words of PostgreSQL.</summary>
    private sealed class FakePostgres : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private Task _accepting = Task.CompletedTask;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public static FakePostgres Start()
        {
            var server = new FakePostgres();
            server._listener.Start();
            server._accepting = server.AcceptAsync();
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => TalkAsync(client));
                }
                catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }
            }
        }

        private async Task TalkAsync(TcpClient client)
        {
            using var owned = client;
            try
            {
                var stream = client.GetStream();
                while (true)
                {
                    var head = await ReadAsync(stream, 4);
                    var length = BinaryPrimitives.ReadInt32BigEndian(head);
                    var body = await ReadAsync(stream, length - 4);
                    var code = body.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(body) : 0;
                    if (code is 80877103 or 80877104)
                    {
                        await stream.WriteAsync("N"u8.ToArray());
                        continue;
                    }
                    break;
                }

                // AuthenticationCleartextPassword
                await stream.WriteAsync(new byte[] { (byte)'R', 0, 0, 0, 8, 0, 0, 0, 3 });
                var type = await ReadAsync(stream, 1);
                var size = BinaryPrimitives.ReadInt32BigEndian(await ReadAsync(stream, 4));
                _ = await ReadAsync(stream, size - 4);
                Assert.Equal((byte)'p', type[0]);

                var fields = new List<byte>();
                foreach (
                    var (tag, text) in new[]
                    {
                        ('S', "FATAL"),
                        ('V', "FATAL"),
                        ('C', "28P01"),
                        ('M', "password authentication failed for user \"alice\""),
                    }
                )
                {
                    fields.Add((byte)tag);
                    fields.AddRange(Encoding.UTF8.GetBytes(text));
                    fields.Add(0);
                }
                fields.Add(0);
                var message = new byte[5 + fields.Count];
                message[0] = (byte)'E';
                BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), 4 + fields.Count);
                fields.CopyTo(message, 5);
                await stream.WriteAsync(message);
            }
            catch (Exception e) when (e is IOException or EndOfStreamException or ObjectDisposedException)
            {
                // the driver hung up
            }
        }

        private static async Task<byte[]> ReadAsync(NetworkStream stream, int count)
        {
            var buffer = new byte[count];
            await stream.ReadExactlyAsync(buffer);
            return buffer;
        }
    }
}
