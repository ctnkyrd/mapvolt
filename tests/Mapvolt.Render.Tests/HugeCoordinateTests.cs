using Mapvolt.Core;
using SkiaSharp;
using static Mapvolt.Render.Tests.Styles;

namespace Mapvolt.Render.Tests;

/// <summary>The work never depends on the size of a coordinate, only on the picture and the number of points.</summary>
public sealed class HugeCoordinateTests
{
    [Theory]
    [InlineData(3e16f, 1f, 1f)]
    [InlineData(3e16f, 4f, 3f)]
    [InlineData(3e16f, 20f, 10f)]
    [InlineData(1e18f, 1f, 1f)]
    [InlineData(1e18f, 4f, 3f)]
    [InlineData(1e18f, 20f, 10f)]
    [InlineData(float.MaxValue, 4f, 3f)]
    public void A_dashed_line_from_far_away_ends(float runUp, float on, float off)
    {
        var style = Of(Rule(line: Line(Red, 1, null, 0, on, off)));
        Guarded.Run($"{runUp} px, [{on}, {off}]", () =>
        {
            var picture = FakePicture.White(4096, 1);
            new Shapes()
                .Line(0, -runUp, 0.5f, 4096, 0.5f)
                .Line(0, -runUp, 0.5f, runUp, 0.5f)
                .Line(0, 10, runUp, 10, -runUp)
                .Line(0, -runUp, -runUp, runUp, runUp, -runUp, runUp)
                .Draw(picture, style);
        });
    }

    /// <summary>
    /// Every pattern that the configuration allows: up to 8 pairs, each length above 0 and at most 1,000. The number
    /// of points follows from the visible length, not from the coordinates.
    /// </summary>
    [Fact]
    public void Random_lines_give_a_bounded_number_of_dashes()
    {
        var random = new Random(17);
        Guarded.Run("random lines", () =>
        {
            using var path = new SkiaPath();
            using var paint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
            var dasher = new Dasher();
            var dashed = 0;
            for (var round = 0; round < 20_000; round++)
            {
                if (DashPattern.Of([.. Dash(random)]) is not { } pattern)
                {
                    continue;
                }
                dashed++;
                var xy = Anywhere(random, random.Next(2, 20));
                var isRing = round % 2 == 0;
                var margin = 2 + random.Next(1500);
                var visible = new SKRect(-margin, -margin, 256 + margin, 256 + margin);
                var before = dasher.Points;
                SkiaBridge.Paint(new byte[4], new PixelSize(1, 1), new Cell(0, 0, 1, 1), 0, (canvas, _) =>
                {
                    dasher.Begin(path);
                    dasher.Add(xy, isRing, pattern, visible, new Dasher.Target(path, canvas, paint, default));
                });
                var rounds = double.Hypot(visible.Width, visible.Height) / pattern.Total + 2;
                var most = xy.Length / 2 * (2 * rounds * (pattern.Lengths.Length / 2) + 2);
                Assert.InRange(dasher.Points - before, 0, (long)most);
            }
            Assert.InRange(dashed, 5_000, 20_000);
        });
    }

    [Fact]
    public void Random_shapes_are_drawn_in_bounded_time()
    {
        var random = new Random(18);
        Guarded.Run(
            "random shapes",
            () =>
            {
                for (var round = 0; round < 300; round++)
                {
                    float Width() => (float)Math.Pow(10, random.NextDouble() * 4 - 1);
                    var line = Line(Red, Width(), Dark, Width(), Dash(random));
                    var shape = (SymbolShape)random.Next(5);
                    var symbol = new Symbol(shape, Width(), Brown, line with { Width = Width() });
                    var shapes = new Shapes();
                    for (var i = 0; i < 5; i++)
                    {
                        shapes.Line(0, Anywhere(random, random.Next(2, 20)));
                        shapes.Polygon(0, Anywhere(random, random.Next(4, 20)));
                        shapes.Point(0, Anywhere(random, 1));
                    }
                    var (width, height) = round % 3 == 0 ? (4096, 1) : (300, 270);
                    shapes.Draw(FakePicture.White(width, height), Of(Rule(Brown, line, symbol)));
                }
            },
            seconds: 60
        );
    }

    /// <summary>Less than a pixel for each pair: nobody would see gaps, only the work would be there.</summary>
    [Theory]
    [InlineData(0.001f, 0.001f)]
    [InlineData(1e-30f, 1e-30f)]
    [InlineData(0f, 0f)]
    [InlineData(0.001f, 0.001f, 0.001f, 0.001f, 0.001f, 0.001f, 0.5f, 0.6f)]
    public void A_pattern_too_fine_to_see_is_a_solid_line(params float[] dash)
    {
        var solid = FakePicture.White(64, 64);
        var fine = FakePicture.White(64, 64);
        new Shapes().Line(0, 3, 5, 60, 50).Draw(solid, Of(Rule(line: Line(Red, 2))));
        new Shapes().Line(0, 3, 5, 60, 50).Draw(fine, Of(Rule(line: Line(Red, 2, null, 0, dash))));

        Assert.Equal(solid.Pixels, fine.Pixels);
    }

    private static float[] Dash(Random random)
    {
        var dash = new float[2 * random.Next(1, 9)];
        for (var i = 0; i < dash.Length; i++)
        {
            dash[i] = (float)Math.Pow(10, random.NextDouble() * (i % 3 == 0 ? 10 : 4) - (i % 3 == 0 ? 7 : 1));
        }
        return dash;
    }

    /// <summary>From 0.001 to 1e18 in both directions, sometimes the same point again.</summary>
    private static float[] Anywhere(Random random, int points)
    {
        var xy = new float[2 * points];
        var largest = random.Next(-2, 19);
        for (var i = 0; i < xy.Length; i++)
        {
            xy[i] =
                i >= 2 && random.Next(10) == 0
                    ? xy[i - 2]
                    : (float)Math.Pow(10, random.NextDouble() * (largest + 3) - 3) * (random.Next(2) * 2 - 1);
        }
        return xy;
    }
}
