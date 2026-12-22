using System.Diagnostics;
using Mapvolt.Core;
using Mapvolt.Render;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>
/// "Too large" is an answer about the map alone. It must not depend on the moment in which another map leaves.
/// </summary>
public sealed class LimitOrBusyTests
{
    /// <summary>Another request takes and returns its memory all the time, so it often leaves between two looks at it.</summary>
    [Fact]
    public async Task A_map_that_fits_alone_is_never_called_too_large()
    {
        // 24 MB for maps: 5 MB of rows and 9 MB for a polygon fit alone, but not beside the 14 MB of the other.
        using var world = new World(
            container: 100_000_000,
            rules: new MapRules { Patience = TimeSpan.FromSeconds(10) }
        );
        world.Source.ChunkRows = 1;
        world.Source["a"] = [.. Enumerable.Range(1, 5).Select(key => FillMemoryTests.Coast(100_001, key))];
        using var stop = new CancellationTokenSource();
        var other = Task.Run(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    world.Budget.TryOpen(MemoryShare.Maps, 14_000_000)?.Dispose();
                }
            },
            TestContext.Current.CancellationToken
        );
        try
        {
            for (var i = 0; i < 40; i++)
            {
                await world.BytesAsync(Request(100, 100, Layer("a", Style(Rule(new Rgba(200, 40, 40, 255))))));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await other;
        }
        world.AssertIdle();
    }

    /// <summary>
    /// While a map waits for the memory of a polygon, its reader goes on with the next layer. That can take what the
    /// polygon needs, but the map fitted when it asked, so the other request is the reason.
    /// </summary>
    [Fact]
    public async Task What_the_reader_takes_during_the_wait_does_not_make_a_map_too_large()
    {
        var patience = TimeSpan.FromMilliseconds(100);
        for (var isFull = false; !isFull; patience *= 2)
        {
            Assert.InRange(patience.TotalSeconds, 0, 10);
            (var end, isFull) = await DrawAsync(patience, others: 5_000_000);
            Assert.Equal("The server is busy.", end); // on a slow machine perhaps before the reader took enough
        }
        Assert.Equal("drawn", (await DrawAsync(patience, others: 0)).End);
    }

    /// <summary>
    /// 24 MB for maps: 18 MB for the polygon of the first layer and its 2 MB of rows fit alone. The second layer is read
    /// when the map has asked for the polygon. IsFull: during the wait its rows took what the polygon needs.
    /// </summary>
    private static async Task<(string End, bool IsFull)> DrawAsync(TimeSpan patience, long others)
    {
        const long Polygon = 200_000 * FillMemory.BytesPerPoint;
        var (rasterizer, rules) = (new Beginning(), new MapRules { Patience = patience });
        using var world = new World(container: 100_000_000, rules: rules, rasterizer: rasterizer);
        world.Source["a"] = [FillMemoryTests.Coast(200_000)];
        world.Source["b"] = [.. Enumerable.Range(1, 100).Select(key => FillMemoryTests.Coast(5_000, key))];
        world.Source.ChunkRows = 1;
        var isFull = false;
        world.Source.BeforeChunk = async (chunks, ct) =>
        {
            // A map that has begun to draw returns its slot when it waits for the polygon, or when the layer is done.
            while (chunks == 1 && (rasterizer.Clock is null || world.Slots.InUse > 0))
            {
                await Task.Delay(1, ct);
            }
            // The clock runs since before the wait, so the wait has not ended here.
            isFull |=
                world.Budget.BytesInUse + Polygon > world.Budget.ShareSize(MemoryShare.Maps)
                && rasterizer.Clock?.Elapsed < patience / 2;
        };
        var end = "drawn";
        using (world.Budget.TryOpen(MemoryShare.Maps, others))
        {
            var style = Style(Rule(new Rgba(200, 40, 40, 255)));
            try
            {
                await world.BytesAsync(Request(100, 100, Layer("a", style), Layer("b", style)));
            }
            catch (MapvoltException e)
            {
                end = e.Message;
            }
        }
        world.AssertIdle();
        return (end, isFull);
    }

    /// <summary>Its clock starts when the first layer is drawn, while the map holds its slot.</summary>
    private sealed class Beginning : IRasterizer
    {
        private readonly SkiaRasterizer _skia = new();
        private volatile Stopwatch? _clock;

        public Stopwatch? Clock => _clock;

        public ILayerPainter Begin(ICpuSlot slot, Picture map, CompiledStyle style, bool overlap, IMemoryLease memory)
        {
            _clock ??= Stopwatch.StartNew();
            return _skia.Begin(slot, map, style, overlap, memory);
        }
    }
}
