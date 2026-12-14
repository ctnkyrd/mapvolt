using Mapvolt.Core;
using static Mapvolt.Render.Tests.Styles;

namespace Mapvolt.Render.Tests;

public sealed class DrawingTests
{
    private static readonly Rgba _white = new(255, 255, 255, 255);

    [Fact]
    public void A_polygon_has_the_exact_colours_of_fill_and_outline()
    {
        var picture = FakePicture.White(64, 64);
        new Shapes().Polygon(0, Shapes.Box(10, 10, 50, 50)).Draw(picture, Of(Rule(Brown, Line(Dark, 4))));

        Assert.Equal(Brown, picture[30, 30]);
        Assert.Equal(Dark, picture[10, 30]);
        Assert.Equal(Dark, picture[9, 30]);
        Assert.Equal(_white, picture[5, 5]);
    }

    [Fact]
    public void A_hole_stays_open_if_it_runs_against_the_shell()
    {
        var picture = FakePicture.White(64, 64);
        float[] hole = [20, 20, 20, 40, 40, 40, 40, 20, 20, 20];
        new Shapes().Polygon(0, Shapes.Box(10, 10, 50, 50), hole).Draw(picture, Of(Rule(Brown)));

        Assert.Equal(_white, picture[30, 30]);
        Assert.Equal(Brown, picture[15, 30]);
    }

    [Fact]
    public void A_colour_with_alpha_paints_every_feature_by_itself()
    {
        var picture = FakePicture.White(64, 64);
        var half = new Rgba(0, 0, 0, 128);
        new Shapes()
            .Polygon(0, Shapes.Box(10, 10, 40, 40))
            .Polygon(0, Shapes.Box(20, 20, 50, 50))
            .Draw(picture, Of(Rule(half)));

        Assert.InRange(picture[15, 15].R, 126, 128);
        Assert.InRange(picture[30, 30].R, 62, 64);
    }

    [Fact]
    public void Opacity_applies_to_the_layer_as_a_whole()
    {
        var picture = FakePicture.White(64, 64);
        var style = Of(Rule(new Rgba(0, 0, 0, 255))) with { Opacity = 0.5f };
        new Shapes().Polygon(0, Shapes.Box(10, 10, 40, 40)).Polygon(0, Shapes.Box(20, 20, 50, 50)).Draw(picture, style);

        Assert.InRange(picture[15, 15].R, 127, 128);
        Assert.Equal(picture[15, 15], picture[30, 30]);
        Assert.Equal(_white, picture[5, 5]);
    }

    [Fact]
    public void Opacity_on_an_empty_picture_gives_premultiplied_colours()
    {
        var picture = FakePicture.Empty(32, 32);
        new Shapes()
            .Polygon(0, Shapes.Box(4, 4, 28, 28))
            .Draw(picture, Of(Rule(new Rgba(200, 100, 0, 255))) with { Opacity = 0.5f });

        Assert.Equal(new Rgba(100, 50, 0, 128), picture[16, 16]);
    }

    [Fact]
    public void All_casings_lie_below_all_lines()
    {
        var picture = FakePicture.White(64, 64);
        var style = Of(Rule(line: Line(Red, 6, Dark, 3)));
        new Shapes().Line(0, 0, 32, 64, 32).Line(0, 32, 0, 32, 64).Draw(picture, style);

        Assert.Equal(Red, picture[32, 32]);
        Assert.Equal(Red, picture[37, 32]); // a casing of the second line would lie here
        Assert.Equal(Red, picture[32, 37]);
        Assert.Equal(Dark, picture[10, 36]);
    }

    [Fact]
    public void The_first_rule_lies_on_top()
    {
        var picture = FakePicture.White(64, 64);
        var style = Of(Rule(Red), Rule(Brown));
        new Shapes().Polygon(0, Shapes.Box(10, 10, 40, 40)).Polygon(1, Shapes.Box(20, 20, 50, 50)).Draw(picture, style);

        Assert.Equal(Red, picture[30, 30]);
        Assert.Equal(Brown, picture[45, 45]);
    }

    [Theory]
    [InlineData(SymbolShape.Circle, true, false, false)]
    [InlineData(SymbolShape.Square, true, true, true)]
    [InlineData(SymbolShape.Triangle, true, false, true)]
    [InlineData(SymbolShape.Diamond, true, false, false)]
    [InlineData(SymbolShape.Cross, true, false, false)]
    public void Symbols_have_their_shape(SymbolShape shape, bool centre, bool topCorner, bool bottomCorner)
    {
        var picture = FakePicture.White(64, 64);
        new Shapes().Point(0, 32, 32).Draw(picture, Of(Rule(symbol: new Symbol(shape, 30, Red, null))));

        Assert.Equal(centre, picture[32, 32] == Red);
        Assert.Equal(topCorner, picture[18, 18] == Red);
        Assert.Equal(bottomCorner, picture[45, 45] == Red || picture[44, 45] == Red);
        Assert.Equal(_white, picture[32, 50]);
        Assert.Equal(_white, picture[14, 32]);
    }

    [Fact]
    public void The_arms_of_a_cross_end_at_its_size()
    {
        var picture = FakePicture.White(128, 128);
        new Shapes().Point(0, 64, 64).Draw(picture, Of(Rule(symbol: new Symbol(SymbolShape.Cross, 20, Red, null))));

        for (var i = 0; i < 128; i++)
        {
            // From 54 to 74 along the middle, whether seen across or down.
            Assert.Equal(i is >= 54 and < 74 ? Red : _white, picture[i, 64]);
            Assert.Equal(i is >= 54 and < 74 ? Red : _white, picture[64, i]);
        }
        Assert.Equal(_white, picture[57, 57]);
    }

    [Fact]
    public void A_symbol_has_an_outline_and_a_multipoint_several_symbols()
    {
        var picture = FakePicture.White(64, 64);
        var symbol = new Symbol(SymbolShape.Circle, 12, Red, Line(Dark, 4));
        new Shapes().Point(0, 16, 16, 48, 48).Draw(picture, Of(Rule(symbol: symbol)));

        Assert.Equal(Red, picture[16, 16]);
        Assert.Equal(Red, picture[48, 48]);
        Assert.Equal(Dark, picture[16, 22]);
    }

    [Fact]
    public void A_rule_draws_only_what_fits_the_kind_of_geometry()
    {
        var picture = FakePicture.White(64, 64);
        new Shapes()
            .Line(0, 0, 10, 64, 10)
            .Point(0, 32, 32)
            .Polygon(0, Shapes.Box(40, 40, 60, 60))
            .Draw(picture, Of(Rule(Red)));

        Assert.Equal(_white, picture[32, 10]);
        Assert.Equal(_white, picture[32, 32]);
        Assert.Equal(Red, picture[50, 50]);
    }

    [Theory]
    [InlineData(2f)]
    [InlineData(5f)]
    public void Dashes_start_at_the_first_point_also_outside_the_picture(float width)
    {
        var picture = FakePicture.White(64, 64);
        new Shapes()
            .Line(0, -1_000_000, 32, 1_000_000, 32)
            .Draw(picture, Of(Rule(line: Line(Red, width, null, 0, 6, 4))));

        for (var x = 0; x < 64; x++)
        {
            Assert.Equal(x % 10 < 6 ? Red : _white, picture[x, 32]); // 1,000,000 is a multiple of 10
        }
    }

    [Fact]
    public void Dashes_go_around_corners_like_those_of_Skia()
    {
        var random = new Random(3);
        for (var round = 0; round < 50; round++)
        {
            var xy = new float[2 * random.Next(2, 12)];
            for (var i = 0; i < xy.Length; i++)
            {
                xy[i] = random.NextSingle() * 140 - 20;
            }
            var ours = FakePicture.White(100, 100);
            new Shapes().Line(0, xy).Draw(ours, Of(Rule(line: Line(Dark, 2, null, 0, 7, 3, 2, 3))));

            var theirs = FakePicture.White(100, 100);
            using var path = new SkiaPath();
            path.Add(xy, closed: false);
            using var dash = SkiaSharp.SKPathEffect.CreateDash([7, 3, 2, 3], 0);
            using var paint = new SkiaSharp.SKPaint
            {
                IsAntialias = true,
                Style = SkiaSharp.SKPaintStyle.Stroke,
                StrokeWidth = 2,
                StrokeJoin = SkiaSharp.SKStrokeJoin.Bevel,
                Color = new SkiaSharp.SKColor(Dark.R, Dark.G, Dark.B),
                PathEffect = dash,
            };
            SkiaBridge.Paint(theirs.Pixels, theirs.Size, new Cell(0, 0, 100, 100), (path, paint), (canvas, p) =>
                p.path.Draw(canvas, p.paint)
            );

            var sum = 0.0;
            for (var i = 0; i < 100 * 100; i++)
            {
                sum += Difference(ours[i % 100, i / 100], theirs[i % 100, i / 100]);
            }
            Assert.InRange(sum / 10_000, 0, 0.25);
        }
    }

    [Theory]
    [InlineData(0.02f)]
    [InlineData(0.1f)]
    [InlineData(0.4f)]
    [InlineData(1.2f)]
    public void Tiny_polygons_do_not_disappear(float side)
    {
        foreach (var rule in new[] { Rule(Brown), Rule(null, Line(Dark, 1)) })
        {
            foreach (var at in new[] { 10f, 10.3f, 10.5f, 10.99f })
            {
                var one = FakePicture.White(24, 24);
                new Shapes().Polygon(0, Shapes.Box(at, at, at + side, at + side)).Draw(one, Of(rule));
                Assert.Contains(Enumerable.Range(0, 24 * 24), i => one[i % 24, i / 24] != _white);
            }
        }
    }

    [Fact]
    public void Tiny_polygons_that_cover_an_area_fill_it()
    {
        var shapes = new Shapes();
        for (var y = 0f; y < 20; y += 0.25f)
        {
            for (var x = 0f; x < 20; x += 0.25f)
            {
                shapes.Polygon(0, Shapes.Box(x, y, x + 0.25f, y + 0.25f));
            }
        }
        var picture = FakePicture.White(20, 20);
        shapes.Draw(picture, Of(Rule(new Rgba(0, 0, 0, 255))), overlap: false);

        // Skia cuts a coverage of 1/16 down to 15 of 255, so 16 of them give 240.
        Assert.InRange(picture[10, 10].R, 0, 15);
    }

    [Fact]
    public void Neighbours_without_overlaps_leave_no_seam()
    {
        var shapes = new Shapes().Polygon(0, Shapes.Box(4, 4, 20.5f, 60)).Polygon(0, Shapes.Box(20.5f, 4, 60, 60));
        var closed = FakePicture.White(64, 64);
        shapes.Draw(closed, Of(Rule(Brown)), overlap: false);
        var seam = FakePicture.White(64, 64);
        shapes.Draw(seam, Of(Rule(Brown)), overlap: true);

        Assert.InRange(Difference(Brown, closed[20, 30]), 0, 2);
        Assert.True(Difference(Brown, seam[20, 30]) > 10);
    }

    [Fact]
    public void Drawing_allocates_nothing_per_shape()
    {
        var random = new Random(5);
        var shapes = new Shapes();
        for (var i = 0; i < 8_000; i++)
        {
            var (x, y) = (random.NextSingle() * 250, random.NextSingle() * 250);
            _ = (i % 4) switch
            {
                0 => shapes.Polygon(0, Shapes.Box(x, y, x + 5, y + 4)),
                1 => shapes.Polygon(0, Shapes.Box(x, y, x + 0.5f, y + 0.5f)),
                2 => shapes.Line(i % 8 == 2 ? 0 : 1, x, y, x + 9, y + 3, x + 12, y + 20),
                _ => shapes.Point(i % 8 == 3 ? 0 : 1, x, y),
            };
        }
        var style = Of(
            Rule(Brown, Line(Dark, 1, Red, 1), new Symbol(SymbolShape.Circle, 6, Red, Line(Dark, 1))),
            Rule(null, Line(Dark, 2, null, 0, 4, 3), new Symbol(SymbolShape.Triangle, 6, Red, null))
        );
        var picture = FakePicture.White(256, 256);
        var (batch, items) = shapes.Build();
        using var slot = new FakeSlot();
        using var painter = new SkiaRasterizer().Begin(slot, picture, style, true, new FakeLease());
        IReadOnlyList<PixelBatch> batches = [batch];

        // The smallest of ten: a garbage collection caused by another test adds the rest of an 8 KB block.
        long Run(int length) => Enumerable.Range(0, 10).Min(_ => Once(length));

        long Once(int length)
        {
            var piece = items.AsSpan(0, length);
            painter.Draw(slot, batches, piece, DrawPass.Casing, default);
            var before = GC.GetAllocatedBytesForCurrentThread();
            painter.Draw(slot, batches, piece, DrawPass.Main, default);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Run(items.Length); // buffers grow and stay
        var few = Run(100);
        var many = Run(items.Length);

        // One surface per cell and call, whatever the number of shapes. Its size varies by 64 bytes. One object per
        // shape would add at least 24 bytes each, 190,000 together.
        Assert.InRange(many - few, -1_000, 1_000);
        Assert.InRange(many, 0, 4_000);
    }
}
