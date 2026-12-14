using System.Buffers;
using Mapvolt.Core;
using Mapvolt.Render;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>A map hands over its slot only between two pieces, so a piece must not be a lot of work.</summary>
public sealed class PieceTests
{
    private static readonly Rgba _red = new(200, 40, 40, 100);

    [Theory]
    [InlineData(1024)] // one sorted run
    [InlineData(100)] // several, merged
    public async Task Large_features_come_in_small_pieces_and_in_the_same_order(int chunkRows)
    {
        // 600 pictures full of colour take 20 seconds on a slow machine, and only the pieces count here.
        var rasterizer = new Recorder(draws: false);
        using var world = new World(rasterizer: rasterizer);
        world.Source.ChunkRows = chunkRows;
        world.Source["a"] = Everywhere(600, 1024);

        await world.BytesAsync(Request(1024, 1024, Layer("a", Style(Rule(_red)))));

        Assert.Equal(Enumerable.Range(0, 600).Select(i => (UInt128)i), rasterizer.Pieces.SelectMany(piece => piece));
        Assert.All(rasterizer.Pieces, piece => Assert.InRange(piece.Length, 1, 80));
        world.AssertIdle();
    }

    [Fact]
    public async Task Small_features_come_in_full_pieces()
    {
        var rasterizer = new Recorder();
        using var world = new World(rasterizer: rasterizer);
        world.Source["a"] = Parcels(4 * 1024, extent: 1024);

        await world.BytesAsync(Request(1024, 1024, Layer("a", Style(Rule(_red)))));

        Assert.Equal(4, rasterizer.Pieces.Count);
    }

    [Fact]
    public async Task Infinite_sizes_still_make_progress()
    {
        var rasterizer = new Recorder();
        using var world = new World(rasterizer: rasterizer);
        world.Source["a"] = [.. Everywhere(50, 1e18), .. Everywhere(50, 1e38)];

        await world.BytesAsync(Request(1024, 1024, Layer("a", Style(Rule(_red, new Stroke(_red, 2, [], null, 0))))));

        Assert.Equal(100, rasterizer.Pieces.Sum(piece => piece.Length));
    }

    [Fact]
    public async Task A_request_ends_while_its_picture_is_encoded()
    {
        using var world = new World(encoder: new Endless());
        world.Source["a"] = Parcels(10);
        world.Limits = world.Limits with { Deadline = TimeSpan.FromMilliseconds(300) };

        var error = await Assert.ThrowsAsync<MapvoltException>(() =>
            world.BytesAsync(Request(64, 64, Layer("a", Style(Rule(_red)))))
        );

        Assert.Equal(ErrorKind.Busy, error.Kind);
        world.AssertIdle();
    }

    private static Row[] Everywhere(int count, double side) =>
        [
            .. Enumerable
                .Range(0, count)
                .Select(i => new Row(
                    (UInt128)i,
                    0,
                    GeometryKind.Polygon,
                    [-side, -side, 2 * side, -side, 2 * side, 2 * side, -side, 2 * side, -side, -side]
                )),
        ];

    private sealed class Recorder(bool draws = true) : IRasterizer
    {
        private readonly SkiaRasterizer _skia = new();

        public List<UInt128[]> Pieces { get; } = [];

        public ILayerPainter Begin(
            ICpuSlot slot,
            Picture target,
            CompiledStyle style,
            bool polygonsOverlap,
            IMemoryLease memory
        ) => new Painter(this, draws ? _skia.Begin(slot, target, style, polygonsOverlap, memory) : null);

        private sealed class Painter(Recorder owner, ILayerPainter? inner) : ILayerPainter
        {
            public void Draw(
                ICpuSlot slot,
                IReadOnlyList<PixelBatch> batches,
                ReadOnlySpan<DrawItem> piece,
                DrawPass pass,
                CancellationToken ct
            )
            {
                owner.Pieces.Add([.. piece.ToArray().Select(item => item.Key)]);
                inner?.Draw(slot, batches, piece, pass, ct);
            }

            public void Dispose() => inner?.Dispose();
        }
    }

    private sealed class Endless : IImageEncoder
    {
        public string ContentType => "test/endless";

        public void Encode(Picture picture, bool opaque, IBufferWriter<byte> output)
        {
            while (true)
            {
                output.GetSpan(16);
                output.Advance(0);
            }
        }
    }
}
