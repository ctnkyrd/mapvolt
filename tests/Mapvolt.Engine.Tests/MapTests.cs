using System.Runtime.InteropServices;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

public sealed class MapTests
{
    private static readonly Rgba _red = new(200, 40, 40, 255);
    private static readonly Rgba _blue = new(40, 40, 200, 255);
    private static readonly Rgba _dark = new(60, 60, 60, 255);

    private static Row Square(int key, int rule, double x, double y, double side) =>
        new((UInt128)key, rule, GeometryKind.Polygon, x, y, x + side, y, x + side, y + side, x, y + side, x, y);

    private static Rgba At(byte[] pixels, int width, int x, int y) =>
        MemoryMarshal.Cast<byte, Rgba>(pixels)[y * width + x];

    [Fact]
    public async Task North_is_up_and_the_background_fills_the_rest()
    {
        using var world = new World();
        world.Source["a"] = [Square(1, 0, 0, 90, 10)];
        var pixels = await world.BytesAsync(Request(100, 100, Layer("a", Style(Rule(_red)))));

        Assert.Equal(_red, At(pixels, 100, 5, 5));
        Assert.Equal(White, At(pixels, 100, 5, 95));
        world.AssertIdle();
    }

    [Fact]
    public async Task The_first_rule_and_the_last_layer_lie_on_top()
    {
        using var world = new World();
        world.Source["a"] = [Square(1, 0, 10, 10, 40), Square(2, 1, 10, 10, 60)];
        world.Source["b"] = [Square(1, 0, 10, 10, 20)];
        var a = Layer("a", Style(Rule(_red), Rule(_blue)));
        var b = Layer("b", Style(Rule(_dark)));

        var pixels = await world.BytesAsync(Request(100, 100, a, b));

        Assert.Equal(_dark, At(pixels, 100, 20, 80));
        Assert.Equal(_red, At(pixels, 100, 40, 60));
        Assert.Equal(_blue, At(pixels, 100, 60, 40));
    }

    [Fact]
    public async Task Rows_that_cannot_be_drawn_are_counted_for_their_layer()
    {
        using var world = new World();
        world.Source.ChunkRows = 2;
        world.Source["whole"] = [Square(1, 0, 10, 10, 40)];
        world.Source["decoder"] = [.. Enumerable.Range(0, 6).Select(i => Square(i, 0, 10, 10, 40))];
        world.Source.Skips["decoder"] = 3; // in each of its three chunks
        world.Source["projection"] =
        [
            Square(1, 0, 10, 10, 40),
            Square(2, 0, double.NaN, 10, 40),
            Square(3, 0, double.NaN, 10, 40), // one row with two shapes
            Square(3, 0, double.PositiveInfinity, 10, 40),
            new Row(4, 0, GeometryKind.Empty), // has no shape, so nothing is missing
        ];
        MapLayer[] layers = [.. new[] { "projection", "whole", "decoder" }.Select(n => Layer(n, Style(Rule(_red))))];

        using (var map = await world.RenderAsync(Request(100, 100, layers)))
        {
            Assert.Equal([("projection", 2), ("decoder", 9)], map.SkippedRows);
        }
        using (var map = await world.RenderAsync(Request(100, 100, layers[1])))
        {
            Assert.Empty(map.SkippedRows);
        }
        world.AssertIdle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_order_of_the_rows_does_not_matter(bool sameKey)
    {
        var rows = Parcels(5_000, rules: 3);
        if (sameKey)
        {
            rows = [.. rows.Select(row => row with { Key = 7 })];
        }
        var translucent = new Rgba(40, 160, 90, 120);
        var layer = Layer("a", Style(Rule(_red, new Stroke(_dark, 1, [], null, 0)), Rule(translucent), Rule(_blue)));
        using var world = new World(encoder: new Render.PngEncoder());
        byte[]? expected = null;
        foreach (var chunkRows in new[] { 1024, 1024, 100, 7 })
        {
            world.Source["a"] = rows;
            world.Source.ChunkRows = chunkRows;
            var png = await world.BytesAsync(Request(256, 256, layer));
            expected ??= png;
            Assert.Equal(expected, png);
            new Random(chunkRows + 1).Shuffle(rows);
        }
        world.AssertIdle();
    }

    [Fact]
    public async Task A_map_equals_its_tiles()
    {
        using var world = new World();
        world.Source["a"] = Parcels(6_000, extent: 1024, size: 20, rules: 2);
        var random = new Random(4);
        world.Source["b"] =
        [
            .. Enumerable
                .Range(0, 800)
                .Select(i => new Row(
                    (UInt128)i,
                    i % 2,
                    GeometryKind.Line,
                    [.. Enumerable.Range(0, 8).Select(_ => random.NextDouble() * 1100 - 40)]
                )),
        ];
        world.Source["c"] =
        [
            .. Enumerable
                .Range(0, 2_000)
                .Select(i => new Row(
                    (UInt128)i,
                    0,
                    GeometryKind.Point,
                    random.NextDouble() * 1024,
                    random.NextDouble() * 1024
                )),
        ];
        MapLayer[] layers =
        [
            Layer("a", Style(Rule(_red, new Stroke(_dark, 1, [], null, 0)), Rule(_blue)) with { Opacity = 0.8f }),
            Layer(
                "b",
                Style(Rule(null, new Stroke(_blue, 3, [], _dark, 1)), Rule(null, new Stroke(_red, 1, [4, 3], null, 0)))
            ),
            Layer(
                "c",
                Style(Rule(symbol: new Symbol(SymbolShape.Circle, 8, _blue, new Stroke(White, 1, [], null, 0))))
            ),
        ];
        var whole = await world.BytesAsync(Request(1024, 1024, layers));
        for (var tile = 0; tile < 16; tile++)
        {
            var (x, y) = (tile % 4 * 256, tile / 4 * 256);
            var box = new Box(x, 1024 - y - 256, x + 256, 1024 - y);
            var part = await world.BytesAsync(Request(box, new PixelSize(256, 256), layers));
            for (var row = 0; row < 256; row++)
            {
                var expected = whole.AsSpan(((y + row) * 1024 + x) * 4, 256 * 4);
                Assert.True(expected.SequenceEqual(part.AsSpan(row * 256 * 4, 256 * 4)), $"tile {tile}, row {row}");
            }
        }
    }

    [Fact]
    public async Task Transparent_maps_start_empty_and_others_with_their_background()
    {
        using var world = new World();
        world.Source["a"] = [];
        var request = Request(10, 10, Layer("a", Style(Rule(_red))));

        Assert.All(await world.BytesAsync(request with { Transparent = true }), value => Assert.Equal(0, value));
        Assert.Equal(_blue, At(await world.BytesAsync(request with { Background = _blue }), 10, 3, 3));
        Assert.Equal(White, At(await world.BytesAsync(Request(10, 10)), 10, 3, 3));
        world.AssertIdle();
    }

    [Fact]
    public async Task A_layer_without_an_active_rule_is_not_read()
    {
        using var world = new World();
        world.Source["b"] = [Square(1, 0, 0, 0, 100)];
        var hidden = Layer("a", Style(Rule(_red, to: 5_000), Rule(_red, from: 5_001)));
        var active = Layer("b", Style(Rule(_blue, from: 5_000, to: 5_001)));

        var pixels = await world.BytesAsync(Request(100, 100, hidden, active, hidden));

        Assert.Equal("b", Assert.Single(world.Source.Queries).Layer.Definition.Name);
        Assert.Equal(_blue, At(pixels, 100, 50, 50));
    }

    [Fact]
    public async Task Each_source_is_read_once_and_layers_keep_their_order()
    {
        using var world = new World();
        world.Source["a"] = [Square(1, 0, 0, 0, 60)];
        world.Add("other")["b"] = [Square(1, 0, 0, 0, 40)];
        world.Source["c"] = [Square(1, 0, 0, 0, 20)];
        var pixels = await world.BytesAsync(
            Request(
                100,
                100,
                Layer("a", Style(Rule(_red))),
                Layer("b", Style(Rule(_blue)), "other"),
                Layer("c", Style(Rule(_dark)))
            )
        );

        Assert.Equal(1, world.Source.Calls);
        Assert.Equal(1, world.Add("other").Calls);
        Assert.Equal(_dark, At(pixels, 100, 10, 90));
        Assert.Equal(_blue, At(pixels, 100, 30, 70));
        Assert.Equal(_red, At(pixels, 100, 50, 50));
    }

    [Fact]
    public async Task The_result_names_its_stages_and_counts_features()
    {
        using var world = new World(encoder: new Render.PngEncoder());
        world.Source["a"] = Parcels(3_000);
        using var result = await world.RenderAsync(Request(256, 256, Layer("a", Style(Rule(_red)))));

        Assert.Equal("image/png", result.ContentType);
        Assert.Equal(3_000, result.FeatureCount);
        Assert.Equal(
            ["plan", "fetch", "decode", "project", "sort", "draw", "encode"],
            result.Timings.Select(timing => timing.Stage)
        );
        Assert.All(result.Timings, timing => Assert.True(timing.Milliseconds >= 0));
        // Only the encoded bytes are still held while the picture is sent.
        Assert.InRange(world.Budget.BytesHeld(MemoryShare.Maps), result.Length, 2 * result.Length + 65_536);
        Assert.Equal(0, world.Slots.InUse);
    }

    [Fact]
    public async Task A_source_that_breaks_off_gives_an_error_and_no_map()
    {
        using var world = new World();
        world.Source["a"] = Parcels(3_000);
        world.Source.LosesLastChunk = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            world.BytesAsync(Request(100, 100, Layer("a", Style(Rule(_red)))))
        );
        world.AssertIdle();
    }

    [Fact]
    public async Task The_query_box_has_a_margin_and_the_rounding_follows_the_pixel()
    {
        using var world = new World();
        world.Source["a"] = [];
        world.Source["b"] = [];
        var style = Style(
            Rule(null, new Stroke(_red, 6, [], _dark, 2)),
            Rule(_red, new Stroke(_red, 90, [], null, 0), to: 10)
        );
        var box = new Box(0, 0, 2_000, 2_000); // 20 m per pixel
        await world.BytesAsync(
            Request(box, new PixelSize(100, 100), Layer("a", style), Layer("b", style, crs: FakeProjection.Degrees))
        );

        var queries = world.Source.Queries.ToArray();
        Assert.Equal(new Box(-120, -120, 2_120, 2_120), queries[0].Box); // 3 + 2 + 1 pixels
        Assert.Equal(1, queries[0].Tolerance, 9);
        Assert.Equal(-0.0012 - 0.005 * 0.0224, queries[1].Box!.Value.MinX, 9);
        Assert.Equal(0.00001, queries[1].Tolerance, 9);
    }

    [Fact]
    public async Task A_box_beyond_the_area_of_use_is_cut_and_one_outside_is_empty()
    {
        using var world = new World();
        world.Source["a"] = [];
        var layer = Layer("a", Style(Rule(_red)), crs: FakeProjection.Degrees);
        await world.BytesAsync(Request(new Box(-3e7, -3e7, 3e7, 3e7), new PixelSize(64, 64), layer));
        await world.BytesAsync(Request(new Box(3e7, 3e7, 4e7, 4e7), new PixelSize(64, 64), layer));

        var query = Assert.Single(world.Source.Queries);
        Assert.Equal(-202, query.Box!.Value.MinX, 6); // 200 and 0.5% of 400
    }
}
