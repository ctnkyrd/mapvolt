using Mapvolt.Core;
using static Mapvolt.Render.Tests.Styles;

namespace Mapvolt.Render.Tests;

/// <summary>A map of 1024 px and its 16 tiles of 256 px differ by at most 2 of 255 in any pixel.</summary>
public sealed class TileTests(ITestOutputHelper output)
{
    private static readonly Random _random = new(11);

    [Fact]
    public void Polygons_with_outlines()
    {
        var shapes = new Shapes();
        for (var i = 0; i < 6_000; i++)
        {
            shapes.Polygon(i % 2, Blob(Anywhere(), Anywhere(), 1 + _random.NextSingle() * 30));
        }
        Compare(shapes, Of(Rule(Brown, Line(Dark, 1)), Rule(Red, Line(Dark, 1.5f))));
    }

    [Fact]
    public void Polygons_without_outlines()
    {
        var shapes = new Shapes();
        for (var i = 0; i < 6_000; i++)
        {
            shapes.Polygon(i % 2, Blob(Anywhere(), Anywhere(), 1 + _random.NextSingle() * 30));
        }
        Compare(shapes, Of(Rule(Brown), Rule(new Rgba(20, 60, 120, 128))) with { Opacity = 0.8f });
    }

    [Theory]
    [InlineData(0.6f)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    [InlineData(5f)]
    public void Lines_with_casings(float width) =>
        Compare(Roads(3_000), Of(Rule(line: Line(Red, width, Dark, 1)), Rule(line: Line(Brown, width))));

    [Theory]
    [InlineData(1f)]
    [InlineData(3f)]
    public void Dashed_lines(float width) =>
        Compare(
            Roads(1_500),
            Of(Rule(line: Line(Red, width, Dark, 1, 4, 3)), Rule(line: Line(Dark, width, null, 0, 9, 4)))
        );

    /// <summary>Up to here a float still holds 1/256 of a pixel.</summary>
    [Fact]
    public void Dashed_lines_that_begin_far_away()
    {
        var shapes = new Shapes();
        for (var i = 0; i < 300; i++)
        {
            var angle = _random.NextSingle() * MathF.Tau;
            var (x, y) = (MathF.Cos(angle) * 60_000, MathF.Sin(angle) * 60_000);
            shapes.Line(i % 2, Anywhere() - x, Anywhere() - y, Anywhere(), Anywhere(), Anywhere() + x, Anywhere() + y);
        }
        Compare(shapes, Of(Rule(line: Line(Red, 2, null, 0, 4, 3)), Rule(line: Line(Dark, 3, null, 0, 20, 10))));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(5f)]
    public void Lines_and_outlines_with_many_points(float width)
    {
        var shapes = new Shapes();
        for (var i = 0; i < 4; i++)
        {
            shapes.Line(0, Wander(3_000));
            shapes.Polygon(0, Wander(3_000));
        }
        Compare(shapes, Of(Rule(new Rgba(20, 60, 120, 60), Line(new Rgba(176, 40, 40, 150), width, Dark, 1))));
    }

    /// <summary>From <see cref="LongLine.From"/> points on only what is near a cell goes to Skia.</summary>
    [Theory]
    [InlineData(1f, false)]
    [InlineData(1f, true)]
    [InlineData(2.9f, false)] // no round corners yet, so a missing one would show
    [InlineData(2.9f, true)]
    [InlineData(6f, false)]
    [InlineData(6f, true)]
    public void A_line_with_many_points_looks_like_the_whole_path(float width, bool isRing)
    {
        // A star of 3,000 points. It begins at a sharp tip and does not cross itself.
        var xy = new float[2 * 3_000];
        for (var i = 0; i < 3_000; i++)
        {
            var turn = i / (isRing ? 2_999f : 3_200f);
            var (sin, cos) = MathF.SinCos(turn * MathF.Tau);
            var radius = 250 + 220 * MathF.Abs(turn * 10 % 2 - 1);
            (xy[2 * i], xy[2 * i + 1]) = (512 + radius * cos, 512 + radius * sin);
        }
        (xy[^2], xy[^1]) = isRing ? (xy[0], xy[1]) : (xy[^2], xy[^1]);

        // Rounding in Skia: of 2,000 to 18,000 pixels on the edge a few are 3 to 10 levels off, to both sides.
        var (count, largest) = CountDifferent(xy, width, isRing);
        Assert.InRange(count, 0, 20);
        Assert.InRange(largest, 0, 12);
    }

    /// <summary>The cells repeat every <see cref="Cells.Side"/> pixels, also west and north of the origin.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 4)]
    [InlineData(-1, -1)]
    [InlineData(-30_000_000_000, 30_000_000_000)]
    public void A_picture_looks_the_same_a_whole_number_of_cells_away(long cellsX, long cellsY)
    {
        var shapes = new Shapes();
        for (var i = 0; i < 200; i++)
        {
            shapes.Polygon(0, Blob(_random.NextSingle() * 100, _random.NextSingle() * 60, 20));
        }
        shapes.Round(256);
        var style = Of(Rule(Brown, Line(Dark, 1.5f)));
        var near = FakePicture.White(100, 60, 200, 230);
        var far = FakePicture.White(100, 60, 200 + cellsX * Cells.Side, 230 + cellsY * Cells.Side);
        var other = FakePicture.White(100, 60, 170, 230);
        shapes.Draw(near, style);
        shapes.Draw(far, style);
        shapes.Draw(other, style);

        Assert.Equal(near.Pixels, far.Pixels);
        Assert.False(near.Pixels.SequenceEqual(other.Pixels)); // the position does matter
    }

    /// <summary>A polygon ring that does not repeat its first point is closed all the same.</summary>
    [Fact]
    public void An_outline_with_many_points_is_closed()
    {
        var ring = new float[2 * 2_001];
        for (var i = 0; i < 2_001; i++)
        {
            var (sin, cos) = MathF.SinCos(i % 2_000 * MathF.Tau / 2_000);
            (ring[2 * i], ring[2 * i + 1]) = (300 + 250 * cos, 300 + 250 * sin);
        }
        var style = Of(Rule(line: Line(Dark, 4)));
        var closed = FakePicture.White(600, 600);
        var open = FakePicture.White(600, 600);
        new Shapes().Polygon(0, ring).Draw(closed, style);
        new Shapes().Polygon(0, ring[..^2]).Draw(open, style);

        Assert.Equal(Dark, closed[549, 300]);
        Assert.Equal(closed.Pixels, open.Pixels);
    }

    /// <summary>
    /// Where a line lies on itself many times, Skia rounds a little differently if it gets another part of the path.
    /// Neither is nearer to the truth: against a picture drawn 8 times as large both are wrong by the same amount.
    /// </summary>
    [Theory]
    [InlineData(5_000)]
    [InlineData(150_000)] // more than one path in each cell
    public void A_tangled_line_looks_almost_like_the_whole_path(int points) =>
        Assert.InRange(CountDifferent(Wander(points), 6, isRing: false).Count, 0, 1024 * 1024 / 1000);

    /// <summary>Pixels that differ by more than 2 from a path with all points, drawn in the same cells.</summary>
    private (int Count, int Largest) CountDifferent(float[] xy, float width, bool isRing)
    {
        var actual = FakePicture.White(1024, 1024);
        var expected = FakePicture.White(1024, 1024);
        var style = Of(Rule(line: Line(Dark, width)));
        new Shapes().Line(0, xy).Draw(actual, style);

        using var path = new SkiaPath();
        using var paint = new RulePaints(style.Rules[0], SkiaSharp.SKBlendMode.SrcOver);
        for (var i = 0; i < 16; i++)
        {
            var cell = new Cell(i % 4 * 256, i / 4 * 256, 256, 256);
            path.Clear();
            path.Add([.. xy.Select((value, at) => value - (at % 2 == 0 ? cell.X : cell.Y))], isRing);
            SkiaBridge.Paint(expected.Pixels, expected.Size, cell, 0, (canvas, _) => path.Draw(canvas, paint.Line!));
        }
        var (count, largest) = (0, 0);
        for (var i = 0; i < 1024 * 1024; i++)
        {
            var difference = Difference(expected[i % 1024, i / 1024], actual[i % 1024, i / 1024]);
            count += difference > 2 ? 1 : 0;
            largest = Math.Max(largest, difference);
        }
        output.WriteLine($"{count} pixels differ by more than 2, the largest difference is {largest}");
        return (count, largest);
    }

    private static float[] Wander(int points)
    {
        var xy = new float[2 * points];
        var (x, y, angle) = (512f, 512f, 0f);
        for (var i = 0; i < points; i++)
        {
            (xy[2 * i], xy[2 * i + 1]) = (MathF.Round(x * 256) / 256, MathF.Round(y * 256) / 256);
            angle += _random.NextSingle() - 0.5f;
            x = Math.Clamp(x + MathF.Cos(angle) * 9, -40, 1064);
            y = Math.Clamp(y + MathF.Sin(angle) * 9, -40, 1064);
        }
        return xy;
    }

    [Theory]
    [InlineData(SymbolShape.Circle)]
    [InlineData(SymbolShape.Square)]
    [InlineData(SymbolShape.Triangle)]
    [InlineData(SymbolShape.Diamond)]
    [InlineData(SymbolShape.Cross)]
    public void Points(SymbolShape shape)
    {
        var shapes = new Shapes();
        for (var i = 0; i < 4_000; i++)
        {
            shapes.Point(0, Anywhere(), Anywhere());
        }
        Compare(shapes, Of(Rule(symbol: new Symbol(shape, 8, new Rgba(32, 96, 192, 255), Line(Dark, 1)))));
    }

    private void Compare(Shapes shapes, CompiledStyle style)
    {
        // Needs a projection that rounds to 1/256 pixel in double precision. Then a shape has the same fractions in
        // the picture and in a tile. Without it the last bit differs, and Skia makes a quarter of a pixel of it.
        shapes.Round(256);
        var whole = FakePicture.White(1024, 1024);
        shapes.Draw(whole, style);
        var histogram = new int[256];
        for (var tile = 0; tile < 16; tile++)
        {
            var (left, top) = (tile % 4 * 256, tile / 4 * 256);
            var part = FakePicture.White(256, 256);
            shapes.Draw(part, style, left, top);
            for (var i = 0; i < 256 * 256; i++)
            {
                var (x, y) = (i % 256, i / 256);
                histogram[Difference(whole[left + x, top + y], part[x, y])]++;
            }
        }
        var largest = Array.FindLastIndex(histogram, n => n > 0);
        output.WriteLine($"largest difference {largest}, pixels above 2: {histogram.Skip(3).Sum()}");
        Assert.InRange(largest, 0, 2);
    }

    private static Shapes Roads(int count)
    {
        var shapes = new Shapes();
        for (var i = 0; i < count; i++)
        {
            var xy = new float[2 * _random.Next(2, 14)];
            var (x, y, angle) = (Anywhere(), Anywhere(), _random.NextSingle() * 6.28f);
            for (var p = 0; p < xy.Length; p += 2)
            {
                (xy[p], xy[p + 1]) = (x, y);
                angle += _random.NextSingle() - 0.5f;
                x += MathF.Cos(angle) * 25;
                y += MathF.Sin(angle) * 25;
            }
            shapes.Line(i % 2, xy);
        }
        return shapes;
    }

    private static float Anywhere() => _random.NextSingle() * 1060 - 18;

    private static float[] Blob(float x, float y, float radius)
    {
        var count = _random.Next(4, 12);
        var ring = new float[2 * count + 2];
        for (var i = 0; i < count; i++)
        {
            var angle = MathF.Tau * i / count;
            var r = radius * (0.6f + 0.4f * _random.NextSingle());
            ring[2 * i] = x + r * MathF.Cos(angle);
            ring[2 * i + 1] = y + r * MathF.Sin(angle);
        }
        (ring[^2], ring[^1]) = (ring[0], ring[1]);
        return ring;
    }
}
