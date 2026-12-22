using Mapvolt.Core;
using Mapvolt.Testing;
using static Mapvolt.Projection.Tests.GridFormulas;

namespace Mapvolt.Projection.Tests;

/// <summary>Whole shapes through the grid into a picture, against the closed formula of a transverse zone.</summary>
public sealed class GridPictureTests : IDisposable
{
    private readonly TestLease _lease = new();

    public void Dispose() => _lease.Dispose();

    /// <summary>Every vertex within 0.1 px and half a step of 1/256. A feature with a bad vertex is empty; the order of rows changes no bit.</summary>
    [Fact]
    public void Shapes_lie_where_the_formula_puts_them_in_any_order_of_rows()
    {
        var table = new Box(100_000, 4_400_000, 160_000, 4_430_000);
        var exact = new Exact((x, y) => FromZone(33, x, y));
        var view = Picture(exact.At, table, 1000, Degrees);
        var grid = PointGrid.Build(exact, table, view);
        double[] shell = [1e5, 4.4e6, 1.5e5, 4.4e6, 1.5e5, 4.43e6, 1e5, 4.4e6]; // the corners lie on the box
        double[] hole = [1.3e5, 4.41e6, 1.4e5, 4.41e6, 1.4e5, 4.412e6, 1.3e5, 4.41e6];
        double[] line = [9e4, 4.39e6, 1.1e5, 4.42e6, 2e5, 4.5e6]; // begins and ends outside
        double[] bad = [1.1e5, 4.41e6, 1.2e5, double.NaN, 1.2e5, 4.42e6, 1.1e5, 4.41e6];

        TestBatch there = new(),
            back = new();
        there.Add(GeometryKind.Polygon, [shell, hole]).Add(GeometryKind.Polygon, [bad]).Add(GeometryKind.Line, [line]);
        back.Add(GeometryKind.Line, [line]).Add(GeometryKind.Polygon, [bad]).Add(GeometryKind.Polygon, [shell, hole]);

        using var pixels = PixelWriter.Write(there, grid, view, 0, _lease);
        using var turned = PixelWriter.Write(back, grid, view, 0, _lease);

        Assert.NotEqual(0, grid.Points);
        Assert.Equal([GeometryKind.Polygon, GeometryKind.Empty, GeometryKind.Line], pixels.Kinds.ToArray());
        Assert.Equal([.. pixels.Xy[16..], .. pixels.Xy[..16]], turned.Xy.ToArray());
        double[] all = [.. shell, .. hole, .. line];
        for (var i = 0; i < all.Length; i += 2)
        {
            var x = At(view.Box.MinX, view.Box.MaxX, pixels.Xy[i] / view.Size.Width);
            var y = At(view.Box.MaxY, view.Box.MinY, pixels.Xy[i + 1] / view.Size.Height);
            Assert.InRange(Pixels(view, exact.At(all[i], all[i + 1]), (x, y)), 0, 0.1 + (0.75 / 256));
        }
    }

    /// <summary>
    /// A map of the world. The shell from 179 to 183 degrees has its centre at 181, so it is drawn on the left, with its
    /// hole. The one from 170 to 185 is drawn on the right. Its hole alone would go to the left, as the second part does.
    /// </summary>
    [Theory]
    [InlineData(179, 183, new[] { -10, 10, 10 })] // (longitude + 180) x 10, for -181, -179 and -179
    [InlineData(170, 185, new[] { 3500, 3610, 10 })]
    public void A_hole_stays_in_its_shell_across_180_degrees(double from, double to, int[] west)
    {
        var exact = new Exact((x, y) => Wrapped(FromZone(177, x, y), 360));
        var view = View(new Box(-180, -90, 180, 90), 3600, 1800, Degrees);
        var grid = PointGrid.Build(exact, new Box(-2e7, -1e7, 2e7, 1e7), view);
        var batch = new TestBatch().Add(GeometryKind.Polygon, [Square(from, to), Square(181, 182)], [Square(181, 182)]);

        using var pixels = PixelWriter.Write(batch, grid, view, 0, _lease);

        Assert.Equal(0, grid.Points);
        for (var ring = 0; ring < 3; ring++)
        {
            Assert.Equal(west[ring], pixels.Xy[ring * 10], 0.01f);
        }

        Assert.Equal((to - from) * (to - from) * 100, pixels.Measures[0].Area, 1f);

        static double[] Square(double west, double east)
        {
            var half = (east - west) / 2;
            (double, double)[] corners = [(west, -half), (east, -half), (east, half), (west, half), (west, -half)];
            return Flat(5, i => ToZone(177, corners[i].Item1, corners[i].Item2));
        }
    }

    /// <summary>
    /// A shape from -100 to 150 degrees is wider than half a turn; in a picture at 145 degrees its first corner is not
    /// nearest to the centre.
    /// </summary>
    [Theory]
    [InlineData(-100, 150, 140, 150)]
    [InlineData(-100, 150, -100, -90)]
    public void A_wide_rectangle_with_four_corners_keeps_its_width(double west, double east, double left, double right)
    {
        var view = View(new Box(left, -80, right, 80), (int)(right - left) * 10, 1600, Degrees);
        var grid = PointGrid.Build(World(), view.Box, view);
        double[] ring = [west, -80, east, -80, east, 80, west, 80, west, -80];
        var batch = new TestBatch().Add(GeometryKind.Polygon, [ring]);

        using var pixels = PixelWriter.Write(batch, grid, view, 0, _lease);

        var expected = Flat(5, i => ((ring[2 * i] - left) * 10, (80 - ring[(2 * i) + 1]) * 10));
        Assert.Equal(expected, pixels.Xy.ToArray().Select(number => (double)number));
        Assert.Equal((east - west) * 10 * 1600, pixels.Measures[0].Area, 1f);
    }

    /// <summary>One bad number and nothing of the shape is drawn, with a grid or without, and its neighbours stay.</summary>
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1.1e9)]
    public void A_shape_with_a_bad_number_is_not_drawn(double bad)
    {
        double[] good = [1, 1, 3, 1, 3, 3, 1, 1];
        foreach (var right in new[] { 4, 180 })
        {
            var view = View(new Box(0, 0, right, 4), 100, 100, Degrees);
            var grid = PointGrid.Build(World(), right == 4 ? view.Box : new Box(0, 0, 400, 4), view);
            Assert.Equal(right == 4 ? 17 : 0, grid.Points);
            for (var i = 0; i < good.Length; i++)
            {
                double[] broken = [.. good];
                broken[i] = bad;
                var batch = new TestBatch().Add(GeometryKind.Point, [Flat(1, _ => (1, 1))]);
                batch.Add(GeometryKind.Point, [broken]).Add(GeometryKind.Line, [good], [broken]);
                batch.Add(GeometryKind.Polygon, [broken]).Add(GeometryKind.Polygon, [good, broken]);
                batch.Add(GeometryKind.Polygon, [good]);

                using var pixels = PixelWriter.Write(batch, grid, view, 0.5f, _lease);

                const GeometryKind none = GeometryKind.Empty;
                Assert.Equal(
                    [GeometryKind.Point, none, none, none, none, GeometryKind.Polygon],
                    pixels.Kinds.ToArray()
                );
                Assert.Equal(10, pixels.Xy.Length);
            }
        }
    }

    /// <summary>Beside the pixels only the longest ring is held in map units, not the whole batch.</summary>
    [Fact]
    public void Memory_grows_with_the_longest_ring()
    {
        var view = View(new Box(0, 0, 10, 10), 100, 100, Degrees);
        var grid = PointGrid.Build(World(), view.Box, view);
        var batch = new TestBatch();
        for (var i = 0; i < 1000; i++)
        {
            batch.Add(GeometryKind.Line, [Flat(100, k => (k / 10.0, i / 100.0))]);
        }

        using TestLease plain = new(),
            moved = new();
        PixelWriter.Write(batch, PointFormula.Linear, view, 0, plain).Dispose();
        PixelWriter.Write(batch, grid, view, 0, moved).Dispose();

        Assert.InRange(moved.Peak - plain.Peak, 0, 2 * 100 * 2 * sizeof(double)); // twice the ring, so rounding up is fine
        Assert.Equal(0, moved.Blocks);
    }

    /// <summary>An edge of more than 256 pieces, or with a point that has no place, has no shape. Its neighbours stay.</summary>
    [Fact]
    public void An_edge_that_cannot_be_followed_is_not_drawn()
    {
        var exact = new Exact((x, y) => y == 7 && x is > 100 and < 140 ? (0, double.NaN) : (x, y), Exact.Degrees);
        var grid = PointGrid.Build(exact, new Box(0, 0, 1e5, 1), WorldInDegrees);
        var batch = new TestBatch();
        foreach (var (length, y) in new[] { (256 * 45, 0), (257 * 45, 0), (180, 7), (91, 7) })
        {
            batch.Add(GeometryKind.Line, [Flat(2, i => (i * length, y))]);
        }

        using var pixels = PixelWriter.Write(batch, grid, WorldInDegrees, 0, _lease);

        const GeometryKind drawn = GeometryKind.Line;
        Assert.Equal([drawn, GeometryKind.Empty, GeometryKind.Empty, drawn], pixels.Kinds.ToArray());
    }

    /// <summary>
    /// Longitude and latitude of the corners, from a polar map. Within 1 degree of the pole a longitude means little. A
    /// line or polygon that reaches in, by a corner or on the way, ends every map. A row that lies in there with all its
    /// shapes (after |) and parts (after ;) ends a map that shows the place (null). Other maps end before it: it keeps
    /// its kind, because Empty would count as lost, but has no parts and a box that touches nothing.
    /// </summary>
    [Theory]
    [InlineData("cell with a corner at the pole", GeometryKind.Polygon, "0 90, 100 80, 120 80, 0 90", true)]
    [InlineData("400 km around", GeometryKind.Polygon, "0 86, 90 86, 180 86, 270 86, 0 86", true)]
    [InlineData("corner at 89.01", GeometryKind.Line, "10 80, 10 89.01", true)]
    [InlineData("line that ends at the pole", GeometryKind.Line, "100 80, 120 85, 0 90", true)]
    [InlineData("line with the pole between", GeometryKind.Line, "100 80, 0 90, 120 85", true)]
    [InlineData("edge across", GeometryKind.Line, "100 80, 280 85", true)]
    [InlineData("edge past the pole at 89.3", GeometryKind.Line, "30 87.95, 170 87.95", true)]
    [InlineData("half square", GeometryKind.Polygon, "270 88, 90 88, 45 87, -45 87, 270 88", true)]
    [InlineData("part in, part out", GeometryKind.Line, "0 89.9, 9 89.9; 0 80, 9 80", true)]
    [InlineData("part out, part in", GeometryKind.Line, "0 80, 9 80; 0 89.9, 9 89.9", true)]
    [InlineData("corner at 88.99", GeometryKind.Line, "10 80, 10 88.99", false)]
    [InlineData("cell cut", GeometryKind.Polygon, "100 88.9, 100 80, 120 80, 120 88.9, 100 88.9", false)]
    [InlineData("400 km around, a line", GeometryKind.Line, "0 86, 90 86, 180 86, 270 86, 360 86", false)]
    [InlineData("700 km beside", GeometryKind.Polygon, "-20 83, 20 83, 20 84, -20 84, -20 83", false)]
    [InlineData("points", GeometryKind.Point, "0 90, 100 89.5", false)]
    [InlineData("building of 30 m", GeometryKind.Polygon, "0 89.9973, 6 89.9973, 3 89.997, 0 89.9973", null)]
    [InlineData("100 km around", GeometryKind.Polygon, "0 89.1, 120 89.1, 240 89.1, 0 89.1", null)]
    [InlineData("two parts in", GeometryKind.Line, "0 89.9, 9 89.9; 90 89.5, 270 89.5", null)]
    [InlineData("shape in, shape out", GeometryKind.Line, "0 89.9, 9 89.9 | 0 80, 9 80", true)]
    [InlineData("shape out, shape in", GeometryKind.Polygon, "0 80, 9 80, 9 81, 0 80 | 0 89.9, 9 89.9, 0 89.9", true)]
    [InlineData("two shapes in", GeometryKind.Line, "0 89.9, 9 89.9 | 90 89.5, 270 89.5", null)]
    public void Shapes_near_a_pole(string name, GeometryKind kind, string corners, bool? fails)
    {
        Assert.NotEmpty(name);
        var shapes = corners.Split('|').Select(Parts).ToArray();
        var (half, top) = ToMetres(180, 85.05);
        foreach (var pole in new[] { 1, -1 })
        {
            Draw(View(new Box(-180, -90, 180, 90), 3600, 1800, Degrees), fails ?? true);
            Draw(View(new Box(-180, pole > 0 ? -90 : 0, 180, pole > 0 ? 0 : 90), 3600, 900, Degrees), fails ?? false);
            Draw(View(new Box(-half, -top, half, top), 3600, 3600, Metres), fails ?? false);

            void Draw(MapView view, bool error)
            {
                var exact = Polar(view.Crs.Id, pole);
                var grid = PointGrid.Build(exact, new Box(-1e6, -1e6, 1e6, 1e6), view);
                var next = Flat(2, i => ToPolar(20 + (10 * i), 50));
                var batch = new TestBatch().AddRow(kind, shapes.Select(ToPolar)).Add(GeometryKind.Line, [next]);
                if (error)
                {
                    var thrown = Assert.Throws<MapvoltException>(() => PixelWriter.Write(batch, grid, view, 0, _lease));
                    Assert.Equal((ErrorKind.InvalidParameter, 0), (thrown.Kind, _lease.Blocks));
                    return;
                }

                using var pixels = PixelWriter.Write(batch, grid, view, 0, _lease);
                Assert.Equal([.. shapes.Select(_ => kind), GeometryKind.Line], pixels.Kinds.ToArray());
                Assert.Equal(2100, pixels.Xy[^2], 0.01f); // (longitude + 180) x 10
                if (fails is null)
                {
                    Assert.Equal((1, 4), (pixels.FirstRing.Length - 1, pixels.Xy.Length)); // of the next row
                    Assert.Equal([.. shapes.Select(_ => 0), 0, 1], pixels.FirstPart.ToArray());
                    var (low, high) = (float.NegativeInfinity, float.PositiveInfinity);
                    var box = new ShapeMeasure(high, high, low, low, 0, 0);
                    Assert.All(pixels.Measures[..^1].ToArray(), measure => Assert.Equal(box, measure));
                }
                else if (kind != GeometryKind.Point)
                {
                    var all = shapes[0].SelectMany(p => p).ToArray();
                    for (var i = 0; i < all.Length; i += 2)
                    {
                        Assert.Equal((all[i] - all[0]) * 10, pixels.Xy[i] - pixels.Xy[0], 0.01);
                    }
                }
            }
        }
    }

    /// <summary>
    /// A table in degrees has a longitude also at a pole, so a frame around the world is drawn. After a change of the
    /// datum the pole lies elsewhere, all its longitudes become one, and a shape would lose its upper edge.
    /// </summary>
    [Theory]
    [InlineData(false, 180, -90, 90, false)]
    [InlineData(true, 180, -90, 90, true)]
    [InlineData(true, 180, -88, 88, false)]
    [InlineData(false, 30, 80, 90, false)]
    [InlineData(true, 30, 80, 90, true)]
    public void A_frame_in_degrees_up_to_the_pole(bool shifted, double east, double south, double north, bool fails)
    {
        var grid = PointGrid.Build(shifted ? Shifted() : World(), WorldInDegrees.Box, WorldInDegrees);
        double[] ring = [-east, south, east, south, east, north, -east, north, -east, south];
        var batch = new TestBatch().Add(GeometryKind.Polygon, [ring]);
        var area = 0.0;
        var error = Record.Exception(() =>
        {
            using var pixels = PixelWriter.Write(batch, grid, WorldInDegrees, 0, _lease);
            area = pixels.Measures[0].Area;
        });

        Assert.Equal(fails ? ErrorKind.InvalidParameter : null, (error as MapvoltException)?.Kind);
        Assert.Equal((fails, 0), (error is not null, _lease.Blocks));
        Assert.Equal(fails ? 0 : 2 * east * (north - south), area, 2.0);
    }
}
