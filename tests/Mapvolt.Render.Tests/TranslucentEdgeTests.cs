using Mapvolt.Core;
using static Mapvolt.Render.Tests.Styles;

namespace Mapvolt.Render.Tests;

/// <summary>What keeps a level edge in its place (<see cref="LevelEdgeTests"/>) must not add colour anywhere.</summary>
public sealed class TranslucentEdgeTests
{
    private const byte Half = 128;

    private static readonly Rgba _black = new(0, 0, 0, Half);

    private static readonly float[] _level = [141.6015625f, 167.25f, 219.7109375f, 167.1171875f];
    private static readonly float[] _steep = [150.25f, 20.5f, 210.75f, 230.125f];

    // Four corners, all sharper or blunter than a right angle. The first is far from the border at column 200.
    private static readonly float[] _polygon = [141.5f, 60.25f, 219.75f, 80.5f, 230.25f, 166.375f, 150.5f, 166.5f];

    /// <summary>
    /// Fill and outline of one feature look like a fill with an outline drawn on top of it, bit by bit. An outline
    /// that shows a dot of its own, or is mixed twice at a corner, does not.
    /// </summary>
    [Theory]
    [InlineData(5f, 0)] // no border in the shape
    [InlineData(5f, 56)] // a border at column 200
    [InlineData(5f, 114)] // a border at column 142, through the first corner
    [InlineData(3f, 56)] // the narrowest line with round corners
    [InlineData(2.5f, 56)]
    [InlineData(1f, 56)]
    public void An_outline_gets_no_dot(float width, int gridX)
    {
        var actual = FakePicture.White(256, 256, gridX);
        var expected = FakePicture.White(256, 256, gridX);

        new Shapes().Polygon(0, _polygon).Draw(actual, Of(Rule(_black, Line(_black, width))));
        new Shapes().Polygon(0, _polygon).Draw(expected, Of(Rule(_black)));
        DrawPlainLine(expected, gridX, _polygon, isRing: true, width);

        Assert.NotEqual(new Rgba(255, 255, 255, 255), actual[180, 100]);
        Assert.Equal(expected.Pixels, actual.Pixels);
    }

    [Theory]
    [InlineData(1f, 0)]
    [InlineData(1f, 56)]
    [InlineData(1.5f, 0)]
    [InlineData(1.5f, 56)]
    [InlineData(2.5f, 0)]
    [InlineData(2.5f, 56)]
    public void A_straight_line_is_nowhere_darker_than_its_colour(float width, int gridX)
    {
        foreach (var line in (float[][])[_level, _steep])
        {
            var picture = FakePicture.White(256, 256, gridX);
            new Shapes().Line(0, line).Draw(picture, Of(Rule(line: Line(_black, width))));

            var darkest = 255;
            for (var i = 0; i < 256 * 256; i++)
            {
                darkest = Math.Min(darkest, picture[i % 256, i / 256].R);
            }
            // One pixel of line that lies on two rows does not reach its colour in either.
            Assert.InRange(darkest, 255 - Half - 1, width > 1 ? 255 - Half + 10 : 254);
        }
    }

    /// <summary>Skia mixes the parts of such a line one by one, so a part that is there twice would be darker.</summary>
    [Theory]
    [InlineData(0.6f, 0)]
    [InlineData(0.6f, 56)]
    [InlineData(1f, 0)]
    [InlineData(1f, 56)]
    public void A_line_up_to_one_pixel_wide_is_drawn_once(float width, int gridX)
    {
        foreach (var line in (float[][])[_level, _steep])
        {
            var actual = FakePicture.White(256, 256, gridX);
            var expected = FakePicture.White(256, 256, gridX);
            new Shapes().Line(0, line).Draw(actual, Of(Rule(line: Line(_black, width))));
            DrawPlainLine(expected, gridX, line, isRing: false, width);

            Assert.Equal(expected.Pixels, actual.Pixels);
        }
    }

    /// <summary>The points as they are, one path in each cell, without the painter of the product.</summary>
    private static void DrawPlainLine(FakePicture picture, int gridX, float[] xy, bool isRing, float width)
    {
        using var paints = new RulePaints(Rule(line: Line(_black, width)), SkiaSharp.SKBlendMode.SrcOver);
        using var path = new SkiaPath();
        var window = new CellWindow();
        for (var x = -gridX; x < picture.Size.Width; x += Cells.Side)
        {
            path.Clear();
            path.Add([.. xy.Select((value, i) => i % 2 == 0 ? value - x : value)], isRing);
            var cell = new Cell(x, 0, Cells.Side, Cells.Side);
            window.Paint(picture.Pixels, picture.Size, cell, 0, (canvas, _) => path.Draw(canvas, paints.Line!));
        }
    }
}
