using Mapvolt.Core;
using static Mapvolt.Render.Tests.Styles;

namespace Mapvolt.Render.Tests;

/// <summary>A nearly level edge keeps its place where the border of a cell cuts the shape.</summary>
public sealed class LevelEdgeTests
{
    private static readonly CompiledStyle _fill = Of(Rule(new Rgba(0, 0, 0, 255)));

    // The upper edge falls from y = 166.367 at the right end to y = 166.5 at the left end.
    private static readonly float[] _polygon =
    [
        141.66796875f,
        204.92578125f,
        219.7734375f,
        204.796875f,
        219.7109375f,
        166.3671875f,
        141.6015625f,
        166.5f,
    ];

    [Theory]
    [InlineData(0)] // no border in the shape
    [InlineData(56)] // a border at column 200
    [InlineData(96)] // a border at column 160
    public void The_upper_edge_of_a_polygon(int gridX)
    {
        var picture = FakePicture.White(256, 256, gridX);
        new Shapes().Polygon(0, _polygon).Draw(picture, _fill);

        AssertUpperEdge(x => picture[x, 166]);
    }

    /// <summary>The same edge as above, as the upper side of a straight line.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(56)]
    [InlineData(96)]
    public void The_upper_edge_of_a_straight_line(int gridX)
    {
        var picture = FakePicture.White(256, 256, gridX);
        new Shapes()
            .Line(0, 141.6015625f, 167.25f, 219.7109375f, 167.1171875f)
            .Draw(picture, Of(Rule(line: Line(new Rgba(0, 0, 0, 255), 1.5f))));

        AssertUpperEdge(x => picture[x, 166]);
    }

    /// <summary>Two web map tiles, asked for one by one, with their common border at column 200.</summary>
    [Fact]
    public void The_upper_edge_of_a_polygon_in_two_tiles()
    {
        var left = FakePicture.White(256, 256);
        var right = FakePicture.White(256, 256, Cells.Side);
        new Shapes().Polygon(0, _polygon).Draw(left, _fill, dx: -56);
        new Shapes().Polygon(0, _polygon).Draw(right, _fill, dx: 200);

        AssertUpperEdge(x => x < 200 ? left[x + 56, 166] : right[x - 200, 166]);
    }

    /// <summary>
    /// Compares row 166 with the exact cover, which is the part of a pixel below the edge. Skia rounds the ends of an
    /// edge to a quarter of a pixel, so up to an eighth is lost or gained.
    /// </summary>
    private static void AssertUpperEdge(Func<int, Rgba> pixel)
    {
        for (var x = 143; x < 219; x++)
        {
            var edge = 166.5 - (x + 0.5 - 141.6015625) * (166.5 - 166.3671875) / (219.7109375 - 141.6015625);
            var cover = 1 - pixel(x).R / 255.0;
            Assert.True(Math.Abs(cover - (167 - edge)) < 0.135, $"Column {x}: {cover:0.00}, exact {167 - edge:0.00}");
        }
    }
}
