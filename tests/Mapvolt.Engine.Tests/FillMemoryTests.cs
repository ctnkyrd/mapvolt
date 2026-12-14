using System.Diagnostics;
using Mapvolt.Core;
using Mapvolt.Render;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>The memory that Skia takes for a very large polygon is booked in the maps share.</summary>
public sealed class FillMemoryTests
{
    private const int Points = 150_000;
    private const long Booked = Points * 90;

    private static readonly Rgba _red = new(200, 40, 40, 255);
    private static readonly MapLayer _filled = Layer("a", Style(Rule(_red, new Stroke(_red, 1, [], null, 0))));
    private static readonly MapLayer _outline = Layer("a", Style(Rule(null, new Stroke(_red, 1, [], null, 0))));

    private static MapRules Patience(int milliseconds) => new() { Patience = TimeSpan.FromMilliseconds(milliseconds) };

    internal static Row Coast(int points, int key = 1)
    {
        var xy = new double[2 * points];
        for (var i = 0; i < points; i++)
        {
            var (sin, cos) = Math.SinCos(i % (points - 1) * Math.Tau / (points - 1));
            (xy[2 * i], xy[2 * i + 1]) = (50 + 40 * cos, 50 + 40 * sin);
        }
        return new Row((UInt128)key, 0, GeometryKind.Polygon, xy);
    }

    [Theory]
    [InlineData(100_000, true, 0)]
    [InlineData(100_001, true, 100_001 * 90)]
    [InlineData(Points, true, Booked)]
    [InlineData(Points, false, 0)] // an outline goes to Skia in parts
    public async Task A_large_filled_polygon_books_while_it_is_drawn(int points, bool isFilled, long booked)
    {
        var rasterizer = new Watcher();
        using var world = new World(rasterizer: rasterizer);
        rasterizer.World = world;
        world.Source["a"] = [Coast(points)];
        world.Source["b"] = Parcels(10);
        var layer = isFilled ? _filled : _outline;

        await world.BytesAsync(Request(100, 100, layer, Layer("b", Style(Rule(_red)))));

        // What is held beside what is really allocated. A reserve of up to two steps of 4 MB belongs to the lease.
        Assert.InRange(rasterizer.Outside[0], booked, booked + (12L << 20));
        Assert.InRange(rasterizer.Outside[^1], 0, 12L << 20); // the next layer
        Assert.Equal((booked, 0), (rasterizer.Fills[0], rasterizer.Fills[^1]));
        world.AssertIdle();
    }

    /// <summary>Never "busy", also while others use the share: trying again would not help.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_polygon_that_can_never_fit_ends_with_the_limit(bool othersWork)
    {
        // 64 MB: 15.4 MB for maps. The polygon needs 18 MB.
        using var world = new World(container: 64_000_000);
        world.Source["a"] = [Coast(200_000)];
        using var other = othersWork ? world.Budget.TryOpen(MemoryShare.Maps, 1_000_000) : null;
        var clock = Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<MapvoltException>(() => world.BytesAsync(Request(100, 100, _filled)));

        Assert.Equal(ErrorKind.LimitReached, error.Kind);
        Assert.Equal(
            "Layer a: 1 features read, then the memory limit of one map (15.3 MB) was reached. Zoom in, or ask the operator for a scale range.",
            error.Message
        );
        Assert.InRange(clock.ElapsedMilliseconds, 0, 1_500); // did not wait
        other?.Dispose();
        world.AssertIdle();
    }

    [Fact]
    public async Task Two_maps_at_the_limit_do_not_wait_for_each_other()
    {
        // 24 MB for maps: each map fits alone, and not while the other holds its rows and its booking.
        var rasterizer = new Watcher { Arrivals = 2 };
        using var world = new World(container: 100_000_000, rules: Patience(300), rasterizer: rasterizer);
        rasterizer.World = world;
        world.Source["a"] = [Coast(230_000)];
        var clock = Stopwatch.StartNew();

        var ends = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(EndAsync)));

        Assert.All(ends, end => Assert.Contains(end, new[] { "drawn", "The server is busy." }));
        Assert.Contains("The server is busy.", ends); // they really were in each other's way
        Assert.InRange(clock.ElapsedMilliseconds, 250, 10_000); // long before the deadline of 20 s
        world.AssertIdle();
        rasterizer.Arrivals = 0;
        Assert.Equal("drawn", await EndAsync());

        async Task<string> EndAsync()
        {
            try
            {
                await world.BytesAsync(Request(100, 100, _filled));
                return "drawn";
            }
            catch (MapvoltException e)
            {
                return e.Message;
            }
        }
    }

    [Fact]
    public async Task A_waiting_map_holds_no_slot_and_goes_on_when_memory_comes_back()
    {
        using var world = new World(container: 100_000_000, rules: Patience(10_000));
        world.Source["a"] = [Coast(Points)];
        using var other = world.Budget.TryOpen(MemoryShare.Maps, 12_000_000);
        var map = world.BytesAsync(Request(100, 100, _filled));
        await UntilItWaitsAsync(world);

        Assert.False(map.IsCompleted);
        other!.Dispose();

        await map;
        world.AssertIdle();
    }

    [Theory]
    [InlineData(false)] // busy after its patience
    [InlineData(true)] // the client leaves
    public async Task A_map_that_waits_in_vain_returns_everything(bool cancel)
    {
        using var world = new World(container: 100_000_000, rules: Patience(cancel ? 20_000 : 200));
        world.Source["a"] = [Coast(Points)];
        using var stop = new CancellationTokenSource();
        using var other = world.Budget.TryOpen(MemoryShare.Maps, 12_000_000);
        var map = world.CancellableAsync(Request(100, 100, _filled), stop.Token);
        if (cancel)
        {
            await UntilItWaitsAsync(world);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => map);
        }
        else
        {
            Assert.Equal(ErrorKind.Busy, (await Assert.ThrowsAsync<MapvoltException>(() => map)).Kind);
        }
        other!.Dispose();
        world.AssertIdle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_end_while_drawing_returns_the_booking(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var rasterizer = new Watcher
        {
            OnDraw = () =>
            {
                if (cancel)
                {
                    stop.Cancel();
                }
                else
                {
                    throw new InvalidOperationException("No drawing today.");
                }
            },
        };
        using var world = new World(rasterizer: rasterizer);
        rasterizer.World = world;
        world.Source["a"] = [Coast(Points)];

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            world.CancellableAsync(Request(100, 100, _filled), stop.Token)
        );

        Assert.Equal(cancel, error is OperationCanceledException);
        Assert.InRange(rasterizer.Outside[0], Booked, long.MaxValue);
        world.AssertIdle();
    }

    /// <summary>Skia gets all rings of all parts of a feature as one shape.</summary>
    [Fact]
    public void All_rings_and_parts_of_a_feature_count_together()
    {
        // Feature 0: one part with two rings, one part with one ring. Feature 1: one ring. Feature 2: a line.
        var batch = new Counts(
            [GeometryKind.Polygon, GeometryKind.Polygon, GeometryKind.Line],
            [0, 2, 3, 4],
            [0, 2, 3, 4, 5],
            [0, 50_000, 90_000, 100_001, 190_001, 900_000]
        );
        var style = Style(Rule(_red), Rule(null, new Stroke(_red, 1, [], null, 0)));
        DrawItem Item(int feature, int rule = 0) => new(0, rule, 0, feature);

        Assert.Equal(100_001 * 90, FillMemory.Of([Item(0), Item(1), Item(2)], [batch], style));
        Assert.Equal(0, FillMemory.Of([Item(1), Item(2), Item(0, rule: 1)], [batch], style));

        var limit = new Counts([GeometryKind.Polygon], [0, 1], [0, 1], [0, 100_000]);
        Assert.Equal(0, FillMemory.Of([Item(0)], [limit], style));
    }

    /// <summary>The map has begun, so it goes before those that only want to begin.</summary>
    [Fact]
    public async Task A_booking_goes_before_maps_that_have_not_begun()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new Gate(100);
        Assert.True(gate.TryTake(90));
        var begins = gate.TakeAsync(60, TimeSpan.FromSeconds(10), ct).AsTask();
        var first = gate.TakeAsync(30, TimeSpan.FromSeconds(10), ct, overtake: true).AsTask();
        var second = gate.TakeAsync(30, TimeSpan.FromSeconds(10), ct, overtake: true).AsTask();

        gate.Release(20);
        Assert.True(await first);
        Assert.False(second.IsCompleted);
        gate.Release(30);
        Assert.True(await second);
        Assert.False(begins.IsCompleted);
        gate.Release(60);
        Assert.True(await begins);
        gate.Release(gate.Used);
    }

    [Fact]
    public async Task A_lease_books_before_a_map_that_has_not_begun()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = new Gate(100);
        Assert.True(share.TryTake(10));
        using var lease = new MemoryLease(share, new NativeBufferCounter(), 10, 100, Texts.Memory);
        Assert.True(share.TryTake(80)); // another map
        var begins = share.TakeAsync(60, TimeSpan.FromSeconds(10), ct).AsTask();
        var books = lease.BookAsync(30, TimeSpan.FromSeconds(10), ct).AsTask();

        share.Release(25);
        using (await books)
        {
            Assert.False(begins.IsCompleted);
        }
        share.Release(55);
        Assert.True(await begins);
        share.Release(60);
    }

    private static async Task UntilItWaitsAsync(World world)
    {
        var clock = Stopwatch.StartNew();
        while (world.Source.Calls == 0 || world.Source.OpenQueries > 0 || world.Slots.InUse > 0 || !IsStable())
        {
            Assert.InRange(clock.ElapsedMilliseconds, 0, 10_000);
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        // Between two steps a map also holds no slot for a moment.
        bool IsStable()
        {
            for (var i = 0; i < 10; i++)
            {
                Thread.Sleep(5);
                if (world.Slots.InUse > 0)
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>Looks at the memory during each call, and can hold maps until several have arrived.</summary>
    private sealed class Watcher : IRasterizer
    {
        private readonly SkiaRasterizer _skia = new();
        private int _arrived;

        public World? World { get; set; }
        public int Arrivals { get; set; }
        public Action? OnDraw { get; init; }

        /// <summary>For each call the bytes that are held and not allocated.</summary>
        public List<long> Outside { get; } = [];

        /// <summary>For each call the bytes that the counters show for polygon fills.</summary>
        public List<long> Fills { get; } = [];

        public ILayerPainter Begin(
            ICpuSlot slot,
            Picture target,
            CompiledStyle style,
            bool polygonsOverlap,
            IMemoryLease memory
        )
        {
            if (Arrivals > 0)
            {
                Interlocked.Increment(ref _arrived);
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _arrived) >= Arrivals, 10_000));
            }
            return new Painter(this, _skia.Begin(slot, target, style, polygonsOverlap, memory));
        }

        private sealed class Painter(Watcher owner, ILayerPainter inner) : ILayerPainter
        {
            public void Draw(
                ICpuSlot slot,
                IReadOnlyList<PixelBatch> batches,
                ReadOnlySpan<DrawItem> piece,
                DrawPass pass,
                CancellationToken ct
            )
            {
                lock (owner.Outside)
                {
                    owner.Fills.Add(owner.World!.Budget.Load.Booked(BookingKind.PolygonFills));
                    owner.Outside.Add(owner.World!.Budget.BytesHeld(MemoryShare.Maps) - owner.World.Budget.BytesInUse);
                }
                owner.OnDraw?.Invoke();
                inner.Draw(slot, batches, piece, pass, ct);
            }

            public void Dispose() => inner.Dispose();
        }
    }

    private sealed class Counts(GeometryKind[] kinds, int[] parts, int[] rings, int[] vertices) : PixelBatch
    {
        public override ReadOnlySpan<GeometryKind> Kinds => kinds;
        public override ReadOnlySpan<int> FirstPart => parts;
        public override ReadOnlySpan<int> FirstRing => rings;
        public override ReadOnlySpan<int> FirstVertex => vertices;
        public override ReadOnlySpan<float> Xy => [];
        public override ReadOnlySpan<ShapeMeasure> Measures => [];

        public override void Dispose() { }
    }
}
