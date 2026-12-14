using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>What a call that the driver does not give back in time must not do to others.</summary>
public sealed class CallLeftBehindTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The buffers of a request come from the pool of the process. A buffer that goes back while the driver still uses
    /// it, or that goes back twice, ends in two requests at once, and one of them draws the rows of the other. The pool
    /// itself reports every buffer, so the test needs nothing from inside the reader. The buffer of the keys stands for
    /// all of them: nobody else takes one of this type. The database goes silent while the query runs, or in the middle
    /// of the rows when the caller leaves.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_buffer_goes_back_once_and_never_while_the_driver_may_use_it(bool whileTheQueryRuns)
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        await using var sources = ReaderDatabase.Sources(
            limits: new PostGisLimits { MaxConnections = 1 },
            connection: proxy.ConnectionString
        );
        var layer = Layers.Layer("reader_tests.roads", geometry: "geom");
        await using var direct = ReaderDatabase.Sources();
        var query = Layers.Query(layer, await direct.Get("city").InspectAsync(layer, Ct), Layers.Everything);
        var source = sources.Get("city");
        // Twice, so that the connection comes from the pool. Then the driver cannot stop the query at once.
        await Layers.ReadAsync(source, [query], ct: Ct);
        await Layers.ReadAsync(source, [query], ct: Ct);

        using var pool = new PoolWatch();
        if (whileTheQueryRuns)
        {
            proxy.FreezeWhenClientSends("ST_MakeEnvelope");
        }

        using var lease = new TestLease();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Record.ExceptionAsync(async () =>
        {
            await foreach (var chunk in source.ReadAsync([query], lease, cancel.Token))
            {
                chunk.Dispose();
                proxy.Freeze();
                break;
            }
        });

        Assert.Equal(1, pool.Rented);
        if (whileTheQueryRuns)
        {
            Assert.True(lease.BlocksMayStayCalled, "the step was not given up, so this test proves nothing");
            Assert.Equal(0, pool.Returned); // the call has ended, the step has not
        }

        proxy.Thaw();
        Assert.Equal(5000, (await Layers.ReadAsync(source, [query], ct: Ct)).Rows); // waits for the only connection
        var clock = Stopwatch.StartNew();
        while (pool.Returned < 2 && clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(20, Ct);
        }

        await Task.Delay(200, Ct); // a second return would come now
        Assert.Equal((2, 2), (pool.Rented, pool.Returned));
    }

    /// <summary>
    /// The driver answers a cancelled token with a question to the server and waits for it. Whoever cancels, such as the
    /// timer of the deadline or the web server when a client leaves, must not wait with it. The connection is new:
    /// on one from the pool the driver puts the question off, and the test would prove nothing.
    /// </summary>
    [Fact]
    public async Task Whoever_cancels_does_not_wait_for_the_database()
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        await using var sources = ReaderDatabase.Sources(connection: proxy.ConnectionString);
        var layer = Layers.Layer("reader_tests.roads", geometry: "geom");
        await using var direct = ReaderDatabase.Sources();
        var query = Layers.Query(layer, await direct.Get("city").InspectAsync(layer, Ct), Layers.Everything);
        proxy.FreezeWhenClientSends("ST_MakeEnvelope");
        using var lease = new TestLease();
        using var cancel = new CancellationTokenSource();

        var reading = Layers.ReadAsync(sources.Get("city"), [query], lease, cancel.Token);
        await proxy.Frozen.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var clock = Stopwatch.StartNew();
        cancel.Cancel(); // CancelAsync would move what is measured here to another thread
        var waited = clock.Elapsed;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        Assert.True(waited < TimeSpan.FromSeconds(1), $"Cancel came back after {waited}"); // the driver waits 10 s
    }

    private sealed class PoolWatch : EventListener
    {
        private readonly int _pool = ArrayPool<UInt128>.Shared.GetHashCode(); // the name of the pool in its events
        private int _rented;
        private int _returned;

        public int Rented => Volatile.Read(ref _rented);

        public int Returned => Volatile.Read(ref _returned);

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Buffers.ArrayPoolEventSource")
            {
                EnableEvents(source, EventLevel.Verbose);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs data)
        {
            var at = data.PayloadNames?.IndexOf("poolId") ?? -1;
            if (at < 0 || Convert.ToInt32(data.Payload![at], CultureInfo.InvariantCulture) != _pool)
            {
                return;
            }

            switch (data.EventName)
            {
                case "BufferRented":
                    Interlocked.Increment(ref _rented);
                    break;
                case "BufferReturned":
                    Interlocked.Increment(ref _returned);
                    break;
            }
        }
    }
}
