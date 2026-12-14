using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// Clients that take their answer slowly. Real sockets, and the rule ten times faster than in the product:
/// 80,000 bytes per second instead of 8,000, and shorter times.
/// </summary>
public sealed class SlowClientTests
{
    private const string Map = Samples.Map130;
    private const int Rate = 80_000;

    private static SlowClientRule Rule(double standstill) =>
        new(Rate, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(standstill));

    private static byte[] Picture(int length)
    {
        var picture = new byte[length];
        new Random(5).NextBytes(picture);
        return picture;
    }

    [Fact]
    public void The_product_asks_for_8_KB_per_second_after_10_seconds_and_no_standstill_of_30()
    {
        Assert.Equal(
            new SlowClientRule(8_000, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)),
            new WmsOptions { PictureSide = _ => 4096 }.SlowClients
        );
    }

    [Theory]
    [InlineData(0)] // reads nothing
    [InlineData(Rate / 8)] // 1 KB/s in the product
    public async Task A_client_that_reads_too_slowly_is_disconnected_and_its_map_returned(int rate)
    {
        await using var server = TestServer.Start(slowClients: Rule(standstill: 4));
        server.Renderer.Picture = Picture(4_000_000);
        using var client = await SlowClient.ConnectAsync(server.Address);

        await client.AskAsync(Map);
        var reading = client.ReadAsync(rate);

        var held = await UntilAsync(() => server.Renderer.DisposedMaps == 1);
        Assert.InRange(held.TotalSeconds, 1, 10);
        client.Hurry = true; // what is still in the buffers of the system
        var answer = await reading;
        // The length was promised and not kept, so nobody takes this for a whole picture.
        Assert.Equal(server.Renderer.Picture.Length, answer.Promised);
        Assert.True(answer.Ended);
        Assert.True(answer.Body.Length < answer.Promised);
        Assert.Contains(server.Log.Lines, line => line.Text.Contains("too slow", StringComparison.Ordinal));
    }

    /// <summary>
    /// The average alone, without the buffers of the system: the client takes 8 KB at a time and never stops.
    /// </summary>
    [Theory]
    [InlineData(Rate / 2, true)]
    [InlineData(Rate * 2, false)]
    public async Task A_client_that_never_stops_must_still_reach_the_least_rate(int rate, bool isCut)
    {
        var ct = TestContext.Current.CancellationToken;
        const int Length = 320_000;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 64 * 1024, useSynchronizationContext: false));
        var cut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rule = new SlowClientRule(Rate, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(30));
        var writer = new PacedWriter(pipe.Writer, rule, () => cut.TrySetResult());
        var started = Stopwatch.GetTimestamp();
        var reading = Task.Run(
            async () =>
            {
                for (var taken = 0L; taken < Length && !cut.Task.IsCompleted; )
                {
                    if (taken > rate * Stopwatch.GetElapsedTime(started).TotalSeconds)
                    {
                        await Task.Delay(5, ct);
                        continue;
                    }
                    var buffer = (await pipe.Reader.ReadAsync(ct)).Buffer;
                    var part = buffer.Slice(0, Math.Min(8 * 1024, buffer.Length));
                    taken += part.Length;
                    pipe.Reader.AdvanceTo(part.End);
                }
                await pipe.Reader.CompleteAsync(); // as after an abort
            },
            ct
        );

        for (var sent = 0; sent < Length; sent += 32_000)
        {
            if ((await writer.WriteAsync(new byte[32_000], ct)).IsCompleted)
            {
                break;
            }
        }
        await reading;

        Assert.Equal(isCut, cut.Task.IsCompleted);
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalSeconds, 0, 6);
    }

    [Fact]
    public async Task Fast_answers_before_give_no_time_to_a_client_that_stops()
    {
        await using var server = TestServer.Start(slowClients: Rule(standstill: 3));
        server.Renderer.Picture = Picture(4_000_000); // at the least rate these would be worth 50 s each
        using var client = await SlowClient.ConnectAsync(server.Address);
        for (var i = 0; i < 2; i++)
        {
            await client.AskAsync(Map);
            Assert.Equal(server.Renderer.Picture, (await client.ReadAsync(int.MaxValue)).Body);
        }

        await client.AskAsync(Map);

        await UntilAsync(() => server.Renderer.DisposedMaps == 2);
        var held = await UntilAsync(() => server.Renderer.DisposedMaps == 3);
        Assert.InRange(held.TotalSeconds, 1, 8);
    }

    [Fact]
    public async Task A_slow_client_above_the_least_rate_gets_the_whole_picture()
    {
        await using var server = TestServer.Start(slowClients: Rule(standstill: 4));
        server.Renderer.Picture = Picture(800_000);
        using var client = await SlowClient.ConnectAsync(server.Address);

        await client.AskAsync(Map);
        var answer = await client.ReadAsync(Rate * 5 / 2); // 20 KB/s in the product

        Assert.Equal(server.Renderer.Picture, answer.Body);
        Assert.DoesNotContain(server.Log.Lines, line => line.Text.Contains("too slow", StringComparison.Ordinal));
    }

    /// <summary>
    /// Between a slow client and the server lie the buffers of the system. They empty in large steps, so the server
    /// sees a pause where the client reads all the time. The rule of Kestrel would cut here (grace and up to 2 s).
    /// </summary>
    [Fact]
    public async Task A_pause_after_a_fast_start_is_allowed()
    {
        await using var server = TestServer.Start(slowClients: Rule(standstill: 8));
        server.Renderer.Picture = Picture(1_500_000);
        using var client = await SlowClient.ConnectAsync(server.Address);

        await client.AskAsync(Map);
        var answer = await client.ReadAsync(int.MaxValue, pauseAt: 800_000, TimeSpan.FromSeconds(5));

        Assert.Equal(server.Renderer.Picture, answer.Body);
    }

    [Fact]
    public async Task Capabilities_follow_the_same_rule()
    {
        await using var server = TestServer.Start(slowClients: Rule(standstill: 3));
        var layer = Samples.Layer("long", FakeProjection.Mercator, null, "default");
        server.Snapshots.Current = Samples.Snapshot(
            null,
            layer with
            {
                Definition = layer.Definition with { Abstract = new string('x', 3_000_000) },
            }
        );
        using var client = await SlowClient.ConnectAsync(server.Address);

        await client.AskAsync("REQUEST=GetCapabilities");

        await UntilAsync(() => server.Log.Lines.Any(line => line.Text.Contains("too slow", StringComparison.Ordinal)));
        var answer = await client.ReadAsync(int.MaxValue);
        Assert.True(answer.Ended);
        Assert.True(answer.Body.Length < answer.Promised);
    }

    [Fact]
    public async Task A_normal_client_notices_nothing()
    {
        await using var server = TestServer.Start();
        server.Renderer.Picture = Picture(8_500_000);

        var started = Stopwatch.GetTimestamp();
        var body = await server.Client.GetByteArrayAsync($"/wms?{Map}", TestContext.Current.CancellationToken);

        Assert.Equal(server.Renderer.Picture, body);
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalSeconds, 0, 5);
        Assert.Equal(1, server.Renderer.DisposedMaps);
    }

    /// <summary>Waits at most 12 s and returns how long it took.</summary>
    private static async Task<TimeSpan> UntilAsync(Func<bool> done)
    {
        var started = Stopwatch.GetTimestamp();
        while (!done())
        {
            Assert.True(Stopwatch.GetElapsedTime(started).TotalSeconds < 12, "Still connected after 12 s.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        return Stopwatch.GetElapsedTime(started);
    }

    /// <param name="Promised">Content-Length.</param>
    /// <param name="Ended">The server ended the connection.</param>
    private sealed record Answer(long Promised, byte[] Body, bool Ended);

    private sealed class SlowClient : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ReceiveBufferSize = 8 * 1024,
        };

        public volatile bool Hurry;

        public static async Task<SlowClient> ConnectAsync(Uri address)
        {
            var client = new SlowClient();
            await client._socket.ConnectAsync(address.Host, address.Port, TestContext.Current.CancellationToken);
            return client;
        }

        public async Task AskAsync(string query) =>
            await _socket.SendAsync(
                Encoding.ASCII.GetBytes($"GET /wms?{query} HTTP/1.1\r\nHost: x\r\n\r\n"),
                TestContext.Current.CancellationToken
            );

        /// <summary>One answer at this many bytes per second. With 0 it reads nothing until told to hurry.</summary>
        public async Task<Answer> ReadAsync(int rate, int pauseAt = int.MaxValue, TimeSpan pause = default)
        {
            var ct = TestContext.Current.CancellationToken;
            using var all = new MemoryStream();
            var (head, promised) = (-1, 0L);
            var buffer = new byte[64 * 1024];
            var started = Stopwatch.GetTimestamp();
            while (head < 0 || all.Length < head + promised)
            {
                if (all.Length >= pauseAt)
                {
                    await Task.Delay(pause, ct);
                    pauseAt = int.MaxValue;
                }
                if (!Hurry && all.Length >= rate * Stopwatch.GetElapsedTime(started).TotalSeconds)
                {
                    await Task.Delay(5, ct);
                    continue;
                }
                int count;
                try
                {
                    var most = rate == int.MaxValue ? buffer.Length : 2048;
                    count = await _socket.ReceiveAsync(buffer.AsMemory(0, most), ct);
                }
                catch (SocketException)
                {
                    count = 0; // reset: also an end
                }
                if (count == 0)
                {
                    return new Answer(promised, Body(), true);
                }
                all.Write(buffer, 0, count);
                if (head < 0)
                {
                    var text = Encoding.Latin1.GetString(all.GetBuffer(), 0, (int)all.Length);
                    head = text.IndexOf("\r\n\r\n", StringComparison.Ordinal) is var end and >= 0 ? end + 4 : -1;
                    if (head > 0)
                    {
                        const string Name = "Content-Length: ";
                        var at = text.IndexOf(Name, StringComparison.Ordinal) + Name.Length;
                        promised = long.Parse(text[at..text.IndexOf('\r', at)], null);
                    }
                }
            }
            return new Answer(promised, Body(), false);

            byte[] Body() => all.ToArray()[Math.Max(head, 0)..];
        }

        public void Dispose() => _socket.Dispose();
    }
}
