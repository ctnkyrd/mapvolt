using System.Runtime.InteropServices;
using Mapvolt.Core;
using Mapvolt.Render;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>
/// Pictures on the same pixel grid show the same pixels, wherever their corners lie. Pixels are counted to the east
/// and to the south from the origin of the CRS.
/// </summary>
public sealed class SeamTests
{
    private const double PixelSize = 0.5971642833948135; // a web map at zoom 18
    private static readonly Rgba _red = new(200, 40, 40, 255);
    private static readonly Rgba _dark = new(60, 60, 60, 255);
    private static readonly Rgba _blue = new(40, 90, 200, 130);

    private static readonly MapLayer[] _layers =
    [
        Layer("parcels", Style(Rule(_red, new Stroke(_dark, 1.5f, [], null, 0)), Rule(_blue)) with { Opacity = 0.8f }),
        Layer(
            "roads",
            Style(
                Rule(null, new Stroke(_red, 5, [], _dark, 1)),
                Rule(null, new Stroke(_dark, 2, [4, 3], null, 0)),
                Rule(null, new Stroke(_blue, 1, [], null, 0))
            )
        ),
        Layer(
            "stops",
            Style(Rule(symbol: new Symbol(SymbolShape.Circle, 8, _blue, new Stroke(_dark, 1, [], null, 0))))
        ),
    ];

    [Theory]
    [InlineData(101, 77, 640, 640)] // east and south of the origin
    [InlineData(-923, -811, 640, 640)] // west and north
    [InlineData(-300, 4_177, 640, 640)] // west and south, across the axis
    [InlineData(-6_000_155, -5_999_871, 640, 640)] // far away
    [InlineData(37, 91, 100, 60)] // smaller than a cell and inside one
    [InlineData(-40, 230, 100, 60)] // smaller than a cell, across four
    [InlineData(256, -512, 4, 700)] // on the grid, very narrow
    public async Task A_picture_equals_the_tiles_below_it(int left, int top, int width, int height)
    {
        using var world = CreateWorld(left, top);
        var picture = await DrawAsync(world, left, top, width, height);

        for (var y = Tile(top); y < top + height; y += 256)
        {
            for (var x = Tile(left); x < left + width; x += 256)
            {
                AssertSame(picture, await DrawAsync(world, x, y, 256, 256));
            }
        }
        world.AssertIdle();

        static int Tile(int pixel) => (int)Math.Floor(pixel / 256.0) * 256;
    }

    [Theory]
    [InlineData(101, 77)]
    [InlineData(-923, -811)]
    public async Task A_large_picture_cut_to_the_size_of_a_small_one_is_the_small_one(int left, int top)
    {
        using var world = CreateWorld(left, top);
        AssertSame(await DrawAsync(world, left - 88, top - 27, 960, 960), await DrawAsync(world, left, top, 640, 640));
    }

    /// <summary>
    /// A picture with an odd width round the corner of a tile. Whether its corner arrives a little below or above
    /// the half is chance.
    /// </summary>
    [Fact]
    public async Task Corners_at_half_a_pixel_go_the_same_way()
    {
        using var world = CreateWorld(0, 0);
        AssertSame(
            await DrawAsync(world, 100.5 - 1e-6, 80.5 + 1e-6, 641, 641),
            await DrawAsync(world, 133.5 + 1e-6, 121.5 - 1e-6, 501, 501)
        );
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(255, 256, 255, 256)]
    [InlineData(-1, -257, -1, -257)]
    [InlineData(10.3, 10.7, 10, 11)]
    [InlineData(-10.3, -10.7, -10, -11)]
    [InlineData(10.5, -10.5, 11, -10)]
    [InlineData(255.6, -0.4, 256, 0)]
    [InlineData(1e15, -1e15, 1_000_000_000_000_000, -1_000_000_000_000_000)]
    public async Task The_place_in_the_grid_follows_from_the_corner(double left, double top, long gridX, long gridY)
    {
        var rasterizer = new CornerRecorder();
        using var world = new World(rasterizer: rasterizer);
        world.Source["a"] = [new Row(1, 0, GeometryKind.Point, 0, 0)];
        var box = new Box(left, -top - 64, left + 64, -top);

        await world.BytesAsync(Request(box, new PixelSize(64, 64), Layer("a", Style(Rule(_red)))));

        Assert.Equal((gridX, gridY), rasterizer.Corner);
    }

    private sealed record Map(double Left, double Top, int Width, int Height, byte[] Pixels);

    private static async Task<Map> DrawAsync(World world, double left, double top, int width, int height)
    {
        var box = new Box(left * PixelSize, -(top + height) * PixelSize, (left + width) * PixelSize, -top * PixelSize);
        var pixels = await world.BytesAsync(Request(box, new PixelSize(width, height), _layers));
        return new Map(left, top, width, height, pixels);
    }

    /// <summary>Compares what both show, and that it is not empty.</summary>
    private static void AssertSame(Map a, Map b)
    {
        var (dx, dy) = ((int)Math.Round(b.Left - a.Left), (int)Math.Round(b.Top - a.Top));
        ReadOnlySpan<uint> p = MemoryMarshal.Cast<byte, uint>(a.Pixels);
        ReadOnlySpan<uint> q = MemoryMarshal.Cast<byte, uint>(b.Pixels);
        var (common, different) = (0, 0);
        for (var y = Math.Max(0, -dy); y < b.Height && y + dy < a.Height; y++)
        {
            for (var x = Math.Max(0, -dx); x < b.Width && x + dx < a.Width; x++)
            {
                common++;
                different += p[(y + dy) * a.Width + x + dx] == q[y * b.Width + x] ? 0 : 1;
            }
        }
        Assert.True(common > 0, "The pictures have nothing in common.");
        Assert.Equal(0, different);
        Assert.NotEqual(-1, p.IndexOfAnyExcept(p[0]));
    }

    /// <summary>Shapes from 400 px before the corner to 1,200 px after it.</summary>
    private static World CreateWorld(int left, int top)
    {
        var random = new Random(left + 7 * top);
        double X() => (left - 400 + random.NextDouble() * 1_600) * PixelSize;
        double Y() => -(top - 400 + random.NextDouble() * 1_600) * PixelSize;
        var world = new World();
        world.Source["parcels"] =
        [
            .. Enumerable
                .Range(0, 2_500)
                .Select(i =>
                {
                    var (x, y, w, h) = (X(), Y(), random.NextDouble() * 40, random.NextDouble() * 40);
                    double[] ring = [x, y, x + w, y + 3, x + w - 2, y + h, x + 1, y + h - 4, x, y];
                    return new Row((UInt128)i, i % 2, GeometryKind.Polygon, ring);
                }),
        ];
        world.Source["roads"] =
        [
            .. Enumerable
                .Range(0, 400)
                .Select(i =>
                {
                    var (x, y, angle) = (X(), Y(), random.NextDouble() * 6);
                    var line = new double[2 * random.Next(2, 14)];
                    for (var p = 0; p < line.Length; p += 2)
                    {
                        (line[p], line[p + 1]) = (x, y);
                        angle += random.NextDouble() - 0.5;
                        (x, y) = (x + 45 * Math.Cos(angle), y + 45 * Math.Sin(angle));
                    }
                    return new Row((UInt128)i, i % 3, GeometryKind.Line, line);
                }),
        ];
        world.Source["stops"] =
        [
            .. Enumerable.Range(0, 900).Select(i => new Row((UInt128)i, 0, GeometryKind.Point, X(), Y())),
        ];
        return world;
    }

    private sealed class CornerRecorder : IRasterizer
    {
        private readonly SkiaRasterizer _skia = new();

        public (long X, long Y) Corner { get; private set; } = (-1, -1);

        public ILayerPainter Begin(
            ICpuSlot slot,
            Picture target,
            CompiledStyle style,
            bool polygonsOverlap,
            IMemoryLease memory
        )
        {
            Corner = (target.GridX, target.GridY);
            return _skia.Begin(slot, target, style, polygonsOverlap, memory);
        }
    }
}
