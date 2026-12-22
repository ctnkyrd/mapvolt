using Mapvolt.Core;
using static Mapvolt.Projection.Tests.GridFormulas;

namespace Mapvolt.Projection.Tests;

/// <summary>
/// The turns of 360 degrees: PROJ gives a longitude within half a turn of 0, and in the picture a shape stays in one
/// piece. PROPOSED: new Longitudes(grid, view), .NextRow() before each row and .Apply(ring, target, kind, near) for each
/// ring. near is the centre of the picture, for a hole that of its shell.
/// </summary>
public sealed class LongitudesTests
{
    private const double Limit = 0.1; // pixels

    /// <summary>
    /// A line from 179 to 181 degrees east. PROJ gives the second half as -180 to -179; in the picture it must go on
    /// where the first half ends. The centre of the line, 180 degrees, comes nearest to that of the picture.
    /// </summary>
    [Theory]
    [InlineData(Degrees, 178, 182, 0)] // the box itself crosses
    [InlineData(Metres, 178, 182, 0)]
    [InlineData(Degrees, 178.8, 179.6, 17)] // the line leaves the grid and then crosses
    [InlineData(Metres, 178.8, 179.6, 17)]
    public void A_line_across_180_degrees_stays_in_one_piece(string crs, double west, double east, int points)
    {
        var turn = Turn(crs);
        var ((minX, _), (maxX, _)) = (ToZone(177, west, 10), ToZone(177, east, 10));
        var table = new Box(minX, 1_100_000, maxX, 1_100_000 + ((maxX - minX) / 2));
        var view = Picture((x, y) => InZone(crs, 177, x, y), table, 200, crs);
        var line = Flat(129, i => ToZone(177, 179 + (i / 64.0), 10));

        var grid = PointGrid.Build(Zone60(crs), table, view);

        Assert.Equal(points, grid.Points);
        foreach (var near in new[] { 0.01, 0.4, 0.5003, -0.4997, 0.6, 1.5, -2.5 })
        {
            var result = Applied(grid, view, line, near * turn);
            var moved = Math.Round(near - (InZone(crs, 177, line[128], line[129]).X / turn)) * turn;
            for (var i = 0; i < result.Length; i += 2)
            {
                var (x, y) = InZone(crs, 177, line[i], line[i + 1]);
                Assert.InRange(Pixels(view, (x + moved, y), (result[i], result[i + 1])), 0, Limit);
            }
        }
    }

    /// <summary>
    /// Whole numbers, table and map in degrees: what the ring gives as x, near the centre of a picture. A tie at half a
    /// turn stays as the exact way gave it. An edge of more than 45 degrees is asked in pieces, because its ends do not
    /// tell how far it goes.
    /// </summary>
    [Theory]
    [InlineData(GeometryKind.Line, 0, new[] { 179.0, 181 }, new[] { 179.0, 181 })] // the centre is a tie
    [InlineData(GeometryKind.Line, -1, new[] { 179.0, 181 }, new[] { -181.0, -179 })]
    [InlineData(GeometryKind.Line, 0, new[] { 0.0, 180 }, new[] { 0.0, 180 })] // the step is a tie
    [InlineData(GeometryKind.Line, 0, new[] { 0.0, -180 }, new[] { 0.0, -180 })]
    [InlineData(GeometryKind.Line, 145, new[] { -100.0, 150 }, new[] { -100.0, 150 })] // wide, from its far end
    [InlineData(GeometryKind.Line, 0, new[] { -170.0, 170, 190, 175 }, new[] { -170.0, 170, 190, 175 })]
    [InlineData(GeometryKind.Line, 0, new[] { -200.0, 200 }, new[] { -200.0, 200 })]
    [InlineData(GeometryKind.Line, 0, new[] { 90.0, 290 }, new[] { -270.0, -70 })] // the ends alone give 160
    [InlineData(GeometryKind.Point, 0, new[] { 179.0, 181, 180, -180 }, new[] { 179.0, -179, 180, -180 })]
    [InlineData(GeometryKind.Point, 180, new[] { 179.0, 181, -10 }, new[] { 179.0, 181, 350 })]
    [InlineData(GeometryKind.Point, -175, new[] { 179.0, 181, 170 }, new[] { -181.0, -179, -190 })]
    public void Longitudes_near_a_picture(GeometryKind kind, double near, double[] x, double[] expected)
    {
        var grid = PointGrid.Build(World(), WorldInDegrees.Box, WorldInDegrees);

        var result = Applied(grid, WorldInDegrees, Flat(x.Length, i => (x[i], 5)), near, kind);

        Assert.Equal(0, grid.Points);
        Assert.Equal(Flat(x.Length, i => (expected[i], 5)), result);
    }

    /// <summary>
    /// Rectangles around the world in three tables. The ends of an edge are the same place, or look close. All corners
    /// keep their longitudes, and a tile whose grid lies elsewhere gives the same bits as a map of the world.
    /// </summary>
    [Theory]
    [InlineData("degrees", 0, 360, 80, 0)] // the centre, 180, is a tie and stays
    [InlineData("degrees", 90, 290, 80, -360)]
    [InlineData("degrees", -180, 180, 90, 0)] // a pole is fine in a table in degrees: it has a longitude there
    [InlineData("mercator", -30, 330, 80, 0)]
    [InlineData("sinusoidal", -30, 330, 88.9, 0)] // 768 km of a parallel, a turn
    [InlineData("sinusoidal", 90, 290, 85, -360)]
    public void A_long_edge_keeps_its_length(string table, double west, double east, double north, double moved)
    {
        var small = View(new Box(10, 0, 11, 1), 256, 256, Degrees);
        (double X, double Y)[] corners = [(west, -north), (east, -north), (east, north), (west, north), (west, -north)];
        var round = table == "sinusoidal";
        var exact = table == "degrees" ? World() : new Exact((x, y) => FromPacific(round, x, y));
        var ring = table == "degrees" ? Flat(5, i => corners[i]) : Flat(5, i => Pacific(corners[i]));
        var ((x0, y0), (x1, y1)) = table == "degrees" ? ((10, 0), (11, 1)) : (Pacific((10, 0)), Pacific((11, 1)));
        var tile = PointGrid.Build(exact, new Box(x0, y0, x1, y1), small);
        var wide = PointGrid.Build(exact, new Box(-2e7, -2e7, 2e7, 2e7), WorldInDegrees);

        var result = Applied(wide, WorldInDegrees, ring, 0, GeometryKind.Polygon);

        Assert.Equal((0, true), (wide.Points, tile.Points > 0));
        Assert.All(Enumerable.Range(0, 5), i => Assert.Equal(corners[i].X + moved, result[2 * i], 1e-6));
        Assert.Equal(result, Applied(tile, small, ring, 0, GeometryKind.Polygon));

        (double, double) Pacific((double X, double Y) place) => ToPacific(round, place.X, place.Y);
    }

    /// <summary>
    /// The equator from 175 degrees east. Up to 1,000 km, in the unit of the table, or 45 degrees nothing but the two
    /// ends is asked, also over 180 degrees. Longer edges are asked in equal pieces, at most 256.
    /// </summary>
    [Theory]
    [InlineData(1, 999_999, 0)]
    [InlineData(1, 1_000_001, 1)]
    [InlineData(1, 2_000_001, 2)]
    [InlineData(1200 / 3937.0, 3_280_800, 0)] // US survey feet: 3,280,833
    [InlineData(1200 / 3937.0, 3_280_900, 1)]
    [InlineData(0, 45, 0)] // degrees
    [InlineData(0, 45.1, 1)]
    [InlineData(0, 256 * 45, 255)]
    public void Only_a_long_edge_asks_for_more_points(double unit, double length, int more)
    {
        var degree = unit == 0 ? 1 : 111_319.49079327358 / unit;
        var exact = new Exact(
            (x, y) => Wrapped((175 + (x / degree), y), 360),
            unit == 0 ? Exact.Degrees : Exact.Metres(unit)
        );
        var grid = PointGrid.Build(exact, new Box(0, 0, 360 * degree, degree), WorldInDegrees);
        var before = exact.Points;

        var result = Applied(grid, WorldInDegrees, [0, 0, length, 0], 175);

        Assert.Equal((0, 2 + more), (grid.Points, exact.Points - before));
        Assert.Equal(length / degree, result[2] - result[0], 1e-6);
    }

    /// <summary>
    /// Near a pole a piece is at most half as long as the way from its nearer end to the pole, but never cut below 55 km.
    /// The edge lies across a meridian of a polar map, its middle at this latitude.
    /// </summary>
    [Theory]
    [InlineData(60, 900_000, 0)]
    [InlineData(80, 900_000, 1)] // 598 km to 555 km are allowed
    [InlineData(88.9, 54_999, 0)]
    [InlineData(88.9, 100_000, 1)]
    public void Pieces_are_shorter_near_a_pole(double latitude, double length, int more)
    {
        var (_, y) = ToPolar(0, latitude);
        foreach (var crs in new[] { Degrees, Metres })
        {
            var view = View(new Box(-180, -90, 180, 90), 360, 180, crs);
            var exact = Polar(crs);
            var grid = PointGrid.Build(exact, new Box(-1e6, -1e6, 1e6, 1e6), view);
            var before = exact.Points;

            var result = Applied(grid, view, [-length / 2, y, length / 2, y]);

            Assert.Equal((0, 2 + more), (grid.Points, exact.Points - before));
            Assert.Equal(Math.Atan2(length / 2, -y) / Math.PI, (result[2] - result[0]) / Turn(crs), 1e-9);
        }
    }

    /// <summary>
    /// A straight line of a conic map that passes 150 km south of the pole, ten times as long as that way on the map to
    /// each side. As seen from the pole it turns by 169 degrees, and the longitude by 1 / n of that: up to 421 degrees.
    /// </summary>
    [Theory]
    [InlineData(0.4)]
    [InlineData(0.6)]
    [InlineData(0.7)]
    [InlineData(0.788)]
    public void A_line_that_passes_a_pole_goes_the_right_way(double n)
    {
        var exact = new Exact((x, y) => Wrapped(FromConic(n, x, y), 360));
        var grid = PointGrid.Build(exact, new Box(-5e6, -9e6, 5e6, 1e6), WorldInDegrees);
        var south = -ConicRadius(n, 90 - (150 / 111.0));

        var result = Applied(grid, WorldInDegrees, [10 * south, south, -10 * south, south]);

        Assert.Equal(0, grid.Points);
        Assert.Equal(2 * FromConic(n, -10 * south, south).X, result[2] - result[0], 1e-6);
    }

    /// <summary>A step of 100 degrees on 50 km: no map has it away from the poles, and nobody can tell the way.</summary>
    [Fact]
    public void A_step_that_is_too_large_ends_the_map()
    {
        var grid = PointGrid.Build(
            new Exact((x, y) => Wrapped((x / 500, 0), 360)),
            new Box(0, 0, 1e6, 1e6),
            WorldInDegrees
        );

        var error = Assert.Throws<MapvoltException>(() => Applied(grid, WorldInDegrees, [0, 0, 50_000, 0]));

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
    }

    [Fact]
    public void No_vertex_and_no_piece_makes_an_object()
    {
        var grid = PointGrid.Build(Polar(Degrees), new Box(-1e6, -1e6, 1e6, 1e6), WorldInDegrees);
        var longitudes = new Longitudes(grid, WorldInDegrees);
        var ring = Flat(5000, i => ToPolar(100 * i, i % 2 == 0 ? 88 : 60));
        var target = new double[ring.Length];
        longitudes.Apply(ring, target, GeometryKind.Line, 0);

        var before = GC.GetAllocatedBytesForCurrentThread();
        longitudes.Apply(ring, target, GeometryKind.Line, 0);

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static double[] Applied(
        PointGrid grid,
        MapView view,
        double[] ring,
        double near = 0,
        GeometryKind kind = GeometryKind.Line
    )
    {
        var target = new double[ring.Length];
        var longitudes = new Longitudes(grid, view);
        longitudes.NextRow();
        longitudes.Apply(ring, target, kind, near);
        return target;
    }
}
