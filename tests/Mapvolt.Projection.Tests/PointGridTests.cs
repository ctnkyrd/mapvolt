using Mapvolt.Core;
using static Mapvolt.Projection.Tests.GridFormulas;

namespace Mapvolt.Projection.Tests;

/// <summary>
/// Section 5 of the specification, "Test points of the 17 x 17 grid". The truth is a closed formula, never the grid.
/// PointGrid.Apply(ring, target) moves every point on its own; the turns of 360 degrees belong to Longitudes.
/// </summary>
public sealed class PointGridTests
{
    private const double Limit = 0.1; // pixels, anywhere. 0.05 px is the limit at the points that decide.

    /// <summary>
    /// By hand, for y of EPSG:3857 around 60 degrees north, H pixels high: a straight line between two points d apart
    /// is wrong by at most d² y'' / 8, with y'' = R tan / cos, and a pixel is R D / (cos H). So the error is
    /// d² tan(60) H / (8 D), with d = 1.04 D / 16: 0.026, 0.10, 0.40 and 1.6 px at 17 points, a quarter with each step.
    /// </summary>
    [Theory]
    [InlineData(0.4, 17, 33 * 33)]
    [InlineData(1.6, 33, 65 * 65)]
    [InlineData(6.3, 65, 129 * 129)]
    [InlineData(25, 0, 33 * 33)]
    public void The_steps_are_17_and_33_and_65_points_and_then_every_vertex(double high, int points, int asked)
    {
        var table = new Box(30, 60 - (high / 2), 30 + high, 60 + (high / 2));
        var view = Picture(ToMetres, table, 4000, Metres) with { Size = new PixelSize(4000, 4000) };
        var exact = new Exact(ToMetres, Exact.Degrees);

        var grid = PointGrid.Build(exact, table, view);
        var built = exact.Points;

        Assert.Equal(points, grid.Points);
        Assert.InRange(built, 1, asked);
        Assert.InRange(Worst(grid, exact, table, view), 0, points == 0 ? 0 : Limit);
        // Between its points a grid asks nobody. Without a grid the vertices go in long calls, not one by one.
        Assert.Equal(points == 0 ? Lattice * Lattice : 0, exact.Points - built);
        Assert.InRange(exact.Calls, 1, exact.Points / 16);
    }

    /// <summary>
    /// One unit is one pixel. The box of 1,040 units with its margin is divided into 128 columns: every eighth is a node
    /// of the first grid, and every point is moved by a distance that depends on its column: <paramref name="a"/> pixels
    /// between those nodes, <paramref name="b"/> at the points that only the 65 step has. So 17 points are wrong by a,
    /// 33 by b - a / 2, and 65 by about b / 2. The limits are 0.05 px, and to go on 0.8 and 0.2 px. No point is asked twice.
    /// </summary>
    [Theory]
    [InlineData(0.049, 0, 17, 33 * 33)]
    [InlineData(0.051, 0.0255, 33, 65 * 65)] // 0.041 in x and 0.031 in y: the distance counts
    [InlineData(0.79, 0.395, 33, 65 * 65)]
    [InlineData(0.81, 0.405, 0, 33 * 33)]
    [InlineData(0.7, 0.54, 0, 129 * 129)] // 33 points: 0.19
    [InlineData(0.7, 0.56, 0, 65 * 65)] // 0.21
    public void A_hopeless_step_ends_the_search_and_no_point_is_asked_twice(double a, double b, int points, int asked)
    {
        var places = new List<(double, double)>();
        var exact = new Exact(
            (x, y) =>
            {
                var column = (int)Math.Round((x + 20) / 1040 * 128);
                places.Add((column, Math.Round((y + 20) / 1040 * 128)));
                var move =
                    column % 8 == 4 ? a
                    : column % 4 == 2 ? b
                    : 0;
                return (x + (0.8 * move), y + (0.6 * move));
            }
        );
        var box = new Box(0, 0, 1000, 1000);

        var grid = PointGrid.Build(exact, box, View(box, 1000, 1000, Metres));

        Assert.Equal(points, grid.Points);
        Assert.InRange(places.Count, 1, asked);
        Assert.Equal(places.Count, places.Distinct().Count());
    }

    /// <summary>The same columns and rows. 0.06 px at one kind of test point alone refuses 17 points; for 33 it is 0.03 px.</summary>
    [Theory]
    [InlineData(4, 4)] // the centre of each cell
    [InlineData(4, 0)] // the middle of its lower and upper edge
    [InlineData(0, 4)] // of its left and right edge
    public void The_centre_and_every_edge_are_tested(int column, int row)
    {
        var box = new Box(0, 0, 1000, 1000);
        var exact = new Exact((x, y) => (Part(x) == column && Part(y) == row ? x + 0.06 : x, y));

        Assert.Equal(33, PointGrid.Build(exact, box, View(box, 1000, 1000, Metres)).Points);

        static int Part(double place) => (int)Math.Round((place + 20) / 1040 * 128) % 8;
    }

    /// <summary>
    /// Between two conformal systems the errors of the two directions cancel on the diagonals of a square cell, so also
    /// in its centre. Halfway along an edge the error is then four times that of any quarter point inside. The side
    /// grows by 5% each time, so some boxes are just accepted, whatever the test points are. The tile to the west has a
    /// grid of its own; on the common edge a line may break by 0.1 px at most.
    /// </summary>
    [Theory]
    [InlineData(Metres, 1)]
    [InlineData(Degrees, 1)]
    [InlineData(Metres, 0.3)]
    [InlineData(Degrees, 2.5)]
    public void No_error_hides_between_the_test_points(string crs, double aspect)
    {
        var exact = Zone(crs);
        for (var side = 20_000.0; side < 2_000_000; side *= 1.05)
        {
            var table = new Box(100_000, 4_400_000, 100_000 + side, 4_400_000 + (side * aspect));
            var west = table with { MinX = 100_000 - side, MaxX = 100_000 };
            var view = Picture(exact.At, table, 1024, crs);
            var grid = PointGrid.Build(exact, table, view);
            var tile = PointGrid.Build(exact, west, Picture(exact.At, west, 1024, crs));
            Assert.InRange(Worst(grid, exact, table, view), 0, Limit);
            for (var i = 0; i <= 200; i++)
            {
                double[] edge = [100_000, 4_400_000 + (side * aspect * i / 200)];
                var (a, b) = (Applied(grid, edge), Applied(tile, edge));
                Assert.InRange(Pixels(view, (a[0], a[1]), (b[0], b[1])), 0, Limit);
            }
        }
    }

    public static TheoryData<string, double[]> Refused =>
        new()
        {
            { "a pole at the edge", [30, 80, 40, 90] },
            { "beyond a pole", [30, 80, 40, 95] },
            { "not a number", [30, double.NaN, 31, 41] },
            { "polar", [-300_000, -200_000, 100_000, 200_000] },
            { "polar, the pole on a grid point", [-100_000, -100_000, 100_000, 100_000] },
            { "zone 60", [200_000, 1_000_000, 400_000, 1_200_000] },
        };

    /// <summary>
    /// No grid where a point has no place, or where neighbours jump: around a pole, and at 180 degrees, which lies
    /// 325 km east of the middle of zone 60 at 10 degrees north. Each vertex then has the bits of the exact way.
    /// </summary>
    [Theory]
    [MemberData(nameof(Refused))]
    public void Where_a_grid_would_be_wrong_every_vertex_is_computed(string name, double[] box)
    {
        var (exact, view) = name.Split(',')[0] switch
        {
            "polar" => (new Exact(FromPolar), View(new Box(-180, 85, 180, 90), 720, 10, Degrees)),
            "zone 60" => (Zone60(Degrees), View(new Box(178, 9, 181, 11), 300, 200, Degrees)),
            _ => (new Exact(ToMetres, Exact.Degrees), View(new Box(3e6, 1e7, 4e6, 2e7), 100, 1000, Metres)),
        };
        var line = Flat(50, i => (box[0] + i, box[1] + (i / 7.0)));

        var grid = PointGrid.Build(exact, new Box(box[0], box[1], box[2], box[3]), view);

        Assert.Equal(0, grid.Points);
        for (var i = 0; i < line.Length; i += 2)
        {
            var (x, y) = exact.At(line[i], line[i + 1]);
            Assert.Equal([x, y], Applied(grid, line[i..(i + 2)]));
        }
    }

    /// <summary>A vertex that is no number, or has no place, does not change the others. Far outside the grid the result is exact.</summary>
    [Fact]
    public void Bad_and_distant_vertices_among_good_ones()
    {
        var table = new Box(30, 50, 31, 51);
        var exact = new Exact(ToMetres, Exact.Degrees);
        var view = Picture(ToMetres, table, 256, Metres);
        var grid = PointGrid.Build(exact, table, view);
        const double None = double.PositiveInfinity;
        (double X, double Y)[] good = [(30.5, 50.5), (30.25, 50.25), (32, 50), (30, 45), (-30, -50)]; // two in the box
        (double X, double Y)[] bad = [(double.NaN, 50.5), (30.5, double.NaN), (None, 50.5), (30.5, -None), (30.5, 2e9)];
        var ring = Flat(10, i => i % 2 == 0 ? good[i / 2] : bad[i / 2]);

        var result = Applied(grid, ring);

        Assert.Equal(17, grid.Points);
        for (var i = 0; i < good.Length; i++)
        {
            var error = Pixels(view, ToMetres(good[i].X, good[i].Y), (result[4 * i], result[(4 * i) + 1]));
            Assert.InRange(error, 0, i < 2 ? Limit : 0);
            Assert.Equal([None, None], result[((4 * i) + 2)..((4 * i) + 4)]);
        }
    }

    [Theory]
    [InlineData(100_000)] // a grid
    [InlineData(6_000_000)] // none
    public void The_same_input_gives_the_same_bits_and_no_vertex_makes_an_object(double side)
    {
        var exact = Zone(Metres);
        var table = new Box(0, 1_000_000, side, 1_000_000 + side);
        var view = Picture(exact.At, table, 1024, Metres);
        var ring = Flat(50_000, i => (i * side / 9e4 * Math.Sin(i), 1e6 + (side * (1 + Math.Cos(i)) / 2)));

        var grid = PointGrid.Build(exact, table, view);
        Assert.Equal(side < 1e6, grid.Points != 0);
        var first = Applied(grid, ring);
        var again = new double[ring.Length];
        var before = GC.GetAllocatedBytesForCurrentThread();
        grid.Apply(ring, again);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(first, again);
        Assert.Equal(first, Applied(PointGrid.Build(exact, table, view), ring));
        Assert.Equal(first[8000..8200], Applied(grid, ring[8000..8200])); // the order of rows is free
    }

    private static Exact Zone(string crs) => new((x, y) => InZone(crs, 33, x, y));

    private static double[] Applied(PointGrid grid, double[] ring)
    {
        var target = new double[ring.Length];
        grid.Apply(ring, target);
        return target;
    }

    private const int Lattice = 151; // steps of 1/150 fall on many parts of a cell of 1.04/16

    /// <summary>The largest error over the box in pixels.</summary>
    private static double Worst(PointGrid grid, Exact exact, Box table, MapView view)
    {
        const double last = Lattice - 1;
        var points = Flat(Lattice * Lattice, i =>
            (At(table.MinX, table.MaxX, i % Lattice / last), At(table.MinY, table.MaxY, i / Lattice / last))
        );
        var result = Applied(grid, points);
        var worst = 0.0;
        for (var i = 0; i < points.Length; i += 2)
        {
            var error = Pixels(view, exact.At(points[i], points[i + 1]), (result[i], result[i + 1]));
            worst = error <= worst ? worst : error; // NaN counts as worse
        }

        return worst;
    }
}
