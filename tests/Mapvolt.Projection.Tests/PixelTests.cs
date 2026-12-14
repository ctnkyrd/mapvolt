using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Projection.Tests;

public sealed class PixelTests : IDisposable
{
    private readonly ClosedFormProjection _projection = new();
    private readonly TestSlot _slot = new();
    private readonly TestLease _lease = new();

    private Crs Mercator => _projection.Resolve("EPSG:3857");
    private Crs Wgs84 => _projection.Resolve("EPSG:4326");

    // 200 x 100 m in 400 x 200 pixels: half a metre per pixel. Not square, so swapped axes show.
    private MapView View => new(Mercator, new Box(1000, 5000, 1200, 5100), new PixelSize(400, 200));

    public void Dispose() => _lease.Dispose();

    private PixelBatch Draw(TestBatch batch, float thinning = 0.25f, MapView? view = null, Crs? from = null) =>
        _projection.ToPixels(_slot, batch, from ?? Mercator, view ?? View, thinning, _lease);

    [Fact]
    public void The_origin_is_the_top_left_corner_and_y_grows_downwards()
    {
        using var pixels = Draw(
            new TestBatch().Add(
                GeometryKind.Point,
                [
                    [1000, 5100],
                ],
                [
                    [1200, 5000],
                ],
                [
                    [1010, 5090],
                ]
            )
        );

        Assert.Equal([0, 0, 400, 200, 20, 20], pixels.Xy.ToArray());
        Assert.Equal([0, 3], pixels.FirstPart.ToArray());
        Assert.Equal(0, pixels.Measures.Length);
    }

    [Fact]
    public async Task Degrees_to_pixels_agree_with_ST_Transform_and_ST_Affine()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT x, y, (ST_X(m) - 3200000) / 10000 * 1000, (5060000 - ST_Y(m)) / 5000 * 500
            FROM (SELECT x, y, ST_Transform(ST_SetSRID(ST_MakePoint(x, y), 4326), 3857) AS m
                  FROM (SELECT 28.7 + 0.0001 * i AS x, 41.3 - 0.00003 * i * i / 100 AS y
                        FROM generate_series(0, 999) i) s) q
            """,
            connection
        );
        var batch = new TestBatch();
        var expected = new List<double>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                batch.Add(
                    GeometryKind.Point,
                    [
                        [reader.GetDouble(0), reader.GetDouble(1)],
                    ]
                );
                expected.Add(reader.GetDouble(2));
                expected.Add(reader.GetDouble(3));
            }
        }

        var view = new MapView(Mercator, new Box(3200000, 5055000, 3210000, 5060000), new PixelSize(1000, 500));
        using var pixels = Draw(batch, view: view, from: Wgs84);

        Assert.Equal(1000, pixels.Kinds.Length);
        for (var i = 0; i < expected.Count; i++)
        {
            // PostGIS does not round. Beyond half a step only a millionth of a pixel is allowed.
            Assert.Equal(expected[i], pixels.Xy[i], (0.5 / 256) + 1e-6);
            Assert.True(float.IsInteger(pixels.Xy[i] * 256), "not a whole step");
        }
    }

    [Fact]
    public void Measures_come_from_the_shape_before_thinning()
    {
        // 0.2 x 0.1 m is 0.4 x 0.2 px: every point is within 0.5 px of the first one
        using var pixels = Draw(
            new TestBatch()
                .Add(
                    GeometryKind.Polygon,
                    [
                        [1010, 5010, 1010.2, 5010, 1010.2, 5010.1, 1010, 5010.1, 1010, 5010],
                    ]
                )
                .Add(
                    GeometryKind.Point,
                    [
                        [1010, 5010],
                    ]
                ),
            thinning: 0.5f
        );

        Assert.Equal(2, pixels.Measures.Length);
        var measure = pixels.Measures[0];
        Assert.Equal(0.08f, measure.Area, 1e-4f);
        Assert.Equal(1.2f, measure.Length, 1e-4f);
        // The box is 20 to 20.4 and 179.8 to 180, in whole steps of 1/256 pixel like the points.
        Assert.Equal(20, measure.MinX);
        Assert.Equal(5222 / 256f, measure.MaxX);
        Assert.Equal(46029 / 256f, measure.MinY);
        Assert.Equal(180, measure.MaxY);
        Assert.Equal(4, pixels.FirstVertex[1]); // the ring stays a ring
        Assert.Equal(pixels.Xy[..2].ToArray(), pixels.Xy[6..8].ToArray());
        Assert.True(Area(pixels.Xy[..8]) > 0.03, "the ring lost its area");
    }

    [Fact]
    public void A_hole_is_taken_from_the_area()
    {
        using var pixels = Draw(
            new TestBatch().Add(
                GeometryKind.Polygon,
                [
                    [1010, 5010, 1020, 5010, 1020, 5020, 1010, 5020, 1010, 5010],
                    [1012, 5012, 1012, 5014, 1014, 5014, 1014, 5012, 1012, 5012],
                ]
            )
        );

        Assert.Equal((100 - 4) * 4, pixels.Measures[0].Area, 1e-2f);
        Assert.Equal([0, 5, 10], pixels.FirstVertex.ToArray());
    }

    [Theory]
    [InlineData(0.25f)]
    [InlineData(1f)]
    [InlineData(0f)]
    public void Thinning_never_moves_a_line_by_more_than_the_limit(float thinning)
    {
        var random = new Random(17);
        for (var round = 0; round < 300; round++)
        {
            var line = new double[2 * random.Next(2, 400)];
            double x = 1050,
                y = 5050;
            for (var i = 0; i < line.Length; i += 2)
            {
                line[i] = x += (random.NextDouble() - 0.5) * 0.4;
                line[i + 1] = y += (random.NextDouble() - 0.5) * 0.4;
            }

            var ring = line.Concat(line.Take(2)).ToArray();
            using var full = Draw(new TestBatch().Add(GeometryKind.Line, [line]).Add(GeometryKind.Polygon, [ring]), 0);
            using var thin = Draw(
                new TestBatch().Add(GeometryKind.Line, [line]).Add(GeometryKind.Polygon, [ring]),
                thinning
            );

            Assert.Equal(line.Length + ring.Length, full.Xy.Length);
            for (var shape = 0; shape < 2; shape++)
            {
                var all = Ring(full, shape);
                var kept = Ring(thin, shape);
                Assert.Equal(all[..2].ToArray(), kept[..2].ToArray());
                Assert.Equal(all[^2..].ToArray(), kept[^2..].ToArray());
                Assert.True(kept.Length >= (shape == 1 && ring.Length >= 8 ? 8 : 4));
                for (var i = 0; i < all.Length; i += 2)
                {
                    Assert.True(
                        Distance(kept, all[i], all[i + 1]) <= thinning + 1e-3,
                        "a dropped point moved the line"
                    );
                }
            }

            Assert.Equal(full.Measures.ToArray(), thin.Measures.ToArray());
        }
    }

    [Fact]
    public void A_tiny_closed_line_does_not_vanish()
    {
        using var pixels = Draw(
            new TestBatch().Add(
                GeometryKind.Line,
                [
                    [1010, 5010, 1010.05, 5010, 1010.05, 5010.05, 1010, 5010],
                ]
            )
        );

        Assert.Equal(3, pixels.Xy.Length / 2);
        Assert.NotEqual(pixels.Xy[..2].ToArray(), pixels.Xy[2..4].ToArray());
    }

    [Fact]
    public void A_picture_and_its_tiles_keep_the_same_points()
    {
        var random = new Random(5);
        var line = new double[4000];
        double x = 1000,
            y = 5050;
        for (var i = 0; i < line.Length; i += 2)
        {
            line[i] = x += random.NextDouble() * 0.2;
            line[i + 1] = y += (random.NextDouble() - 0.5) * 0.2;
        }

        using var picture = Draw(new TestBatch().Add(GeometryKind.Line, [line]));
        for (var tile = 0; tile < 4; tile++)
        {
            var box = new Box(1000 + (50 * tile), 5050, 1050 + (50 * tile), 5100);
            using var part = Draw(
                new TestBatch().Add(GeometryKind.Line, [line]),
                view: new MapView(Mercator, box, new PixelSize(100, 100))
            );
            Assert.Equal(picture.Xy.Length, part.Xy.Length);
            for (var i = 0; i < part.Xy.Length; i += 2)
            {
                Assert.Equal(picture.Xy[i] - (100 * tile), part.Xy[i], 1e-3f);
                Assert.Equal(picture.Xy[i + 1], part.Xy[i + 1], 1e-3f);
            }
        }
    }

    /// <summary>The same, against the true position of each point and without any allowance.</summary>
    [Theory]
    [InlineData(0.25f)]
    [InlineData(0.01f)]
    public void Thinning_and_rounding_together_stay_within_the_limit(float thinning)
    {
        var random = new Random(23);
        for (var round = 0; round < 300; round++)
        {
            var line = Walk(random, 1050, 5050, 400, thinning);
            using var pixels = Draw(new TestBatch().Add(GeometryKind.Line, [line]), thinning);

            Assert.True(pixels.Xy.Length < line.Length, "nothing was dropped");
            for (var i = 0; i < line.Length; i += 2)
            {
                var distance = Distance(pixels.Xy, (line[i] - 1000) * 2, (5100 - line[i + 1]) * 2);
                Assert.True(distance <= thinning, $"a point is {distance} pixels away from the line");
            }
        }
    }

    /// <summary>
    /// Not nearly the same: equal. Skia draws on a grid of its own, where the last bit of a number can move a symbol.
    /// </summary>
    [Theory]
    [InlineData(6)]
    [InlineData(14)]
    [InlineData(18)]
    public void A_picture_and_its_16_tiles_have_equal_numbers(int zoom)
    {
        var (batch, column, row) = Scene(zoom);
        using var picture = Draw(batch, view: Tile(zoom, column, row, 4));
        for (var tile = 0; tile < 16; tile++)
        {
            int left = 256 * (tile % 4),
                top = 256 * (tile / 4);
            using var part = Draw(batch, view: Tile(zoom, column + (tile % 4), row + (tile / 4), 1));

            Assert.Equal(picture.Kinds.ToArray(), part.Kinds.ToArray());
            Assert.Equal(picture.FirstVertex.ToArray(), part.FirstVertex.ToArray());
            for (var i = 0; i < part.Xy.Length; i += 2)
            {
                Assert.Equal(picture.Xy[i] - left, part.Xy[i]);
                Assert.Equal(picture.Xy[i + 1] - top, part.Xy[i + 1]);
            }

            for (var i = 0; i < part.Measures.Length; i++)
            {
                if (part.Kinds[i] == GeometryKind.Point)
                {
                    continue; // has no measure
                }

                var (whole, own) = (picture.Measures[i], part.Measures[i]);
                Assert.Equal((whole.MinX - left, whole.MinY - top), (own.MinX, own.MinY));
                Assert.Equal((whole.MaxX - left, whole.MaxY - top), (own.MaxX, own.MaxY));
                Assert.Equal(whole.Area, own.Area, whole.Area * 1e-6f);
            }
        }
    }

    /// <summary>Then the two grids do not meet. Each is still right to half a step, so they differ by at most one.</summary>
    [Fact]
    public void A_corner_between_two_pixels_costs_at_most_one_step()
    {
        const int Zoom = 14;
        const double Shift = 0.37;
        var (batch, column, row) = Scene(Zoom);
        using var picture = Draw(batch, view: Tile(Zoom, column, row, 4));
        using var part = Draw(batch, view: Tile(Zoom, column + (Shift / 256), row + (Shift / 256), 1));

        Assert.Equal(picture.FirstVertex.ToArray(), part.FirstVertex.ToArray());
        for (var i = 0; i < part.Xy.Length; i++)
        {
            Assert.Equal(picture.Xy[i] - Shift, part.Xy[i], (1 / 256.0) + 1e-6);
        }
    }

    [Fact]
    public void Points_that_fall_together_keep_a_ring_closed_and_a_line_a_line()
    {
        // Half a metre is one pixel: the points are 0.0004 pixels apart, a tenth of a step.
        const double Near = 0.0002;
        using var pixels = Draw(
            new TestBatch()
                .Add(
                    GeometryKind.Line,
                    [
                        [1010, 5010, 1020, 5010, 1020, 5020, 1020 + Near, 5020],
                    ]
                )
                .Add(
                    GeometryKind.Polygon,
                    [
                        [1010, 5010, 1020, 5010, 1020, 5020, 1010 + Near, 5010, 1010, 5010],
                    ]
                )
                .Add(
                    GeometryKind.Polygon,
                    [
                        [1010, 5010, 1010 + Near, 5010, 1010 + Near, 5010 + Near, 1010, 5010],
                    ]
                )
        );

        Assert.Equal([GeometryKind.Line, GeometryKind.Polygon, GeometryKind.Polygon], pixels.Kinds.ToArray());
        Assert.Equal([20, 180, 40, 180, 40, 160, 40, 160], Ring(pixels, 0).ToArray());
        Assert.Equal([20, 180, 40, 180, 40, 160, 20, 180, 20, 180], Ring(pixels, 1).ToArray());
        Assert.Equal([20, 180, 20, 180, 20, 180, 20, 180], Ring(pixels, 2).ToArray());
    }

    [Fact]
    public void Shapes_beyond_85_degrees_and_at_the_pole_are_finite_and_shapes_beyond_the_pole_become_empty()
    {
        var world = new MapView(Mercator, Mercator.AreaOfUse, new PixelSize(256, 256));
        using var pixels = Draw(
            new TestBatch()
                .Add(
                    GeometryKind.Polygon,
                    [
                        [-180, -90, 180, -90, 180, -60, -180, -60, -180, -90],
                    ]
                )
                .Add(
                    GeometryKind.Polygon,
                    [
                        [0, 80, 10, 95, 10, 80, 0, 80],
                    ],
                    [
                        [0, 0, 1, 1, 1, 0, 0, 0],
                    ]
                )
                .Add(
                    GeometryKind.Line,
                    [
                        [0, 86, 10, 89.9],
                    ]
                )
                .Add(GeometryKind.Empty)
                .Add(
                    GeometryKind.Point,
                    [
                        [0, 0],
                    ]
                ),
            view: world,
            from: Wgs84
        );

        Assert.Equal(
            [GeometryKind.Polygon, GeometryKind.Empty, GeometryKind.Line, GeometryKind.Empty, GeometryKind.Point],
            pixels.Kinds.ToArray()
        );
        Assert.Equal([0, 1, 1, 2, 2, 3], pixels.FirstPart.ToArray());
        Assert.Equal([0, 1, 2, 3], pixels.FirstRing.ToArray());
        Assert.Equal([0, 5, 7, 8], pixels.FirstVertex.ToArray());
        Assert.All(pixels.Xy.ToArray(), value => Assert.True(float.IsFinite(value)));
        Assert.Equal([128, 128], pixels.Xy[^2..].ToArray());
    }

    [Fact]
    public void A_view_without_an_area_gives_empty_shapes_and_no_numbers_that_are_not_finite()
    {
        using var pixels = Draw(
            new TestBatch().Add(
                GeometryKind.Line,
                [
                    [1010, 5010, 1020, 5020],
                ]
            ),
            view: new MapView(Mercator, new Box(1000, 5000, 1000, 5000), new PixelSize(10, 10))
        );

        Assert.Equal([GeometryKind.Empty], pixels.Kinds.ToArray());
        Assert.Equal(0, pixels.Xy.Length);
    }

    [Fact]
    public void An_empty_batch_is_fine()
    {
        using var pixels = Draw(new TestBatch());

        Assert.Equal(0, pixels.Kinds.Length);
        Assert.Equal([0], pixels.FirstPart.ToArray());
    }

    /// <summary>The box as a client computes it: from the corner of the world, for each tile anew.</summary>
    private MapView Tile(int zoom, double column, double row, int tiles)
    {
        var world = Mercator.AreaOfUse;
        var side = (world.MaxX - world.MinX) / Math.Pow(2, zoom);
        return new MapView(
            Mercator,
            new Box(
                world.MinX + (column * side),
                world.MaxY - ((row + tiles) * side),
                world.MinX + ((column + tiles) * side),
                world.MaxY - (row * side)
            ),
            new PixelSize(256 * tiles, 256 * tiles)
        );
    }

    /// <summary>Points, lines and rings, large and tiny, over a picture of 4 x 4 tiles and a little beyond it.</summary>
    private (TestBatch Batch, int Column, int Row) Scene(int zoom)
    {
        var world = Mercator.AreaOfUse;
        var side = (world.MaxX - world.MinX) / Math.Pow(2, zoom);
        var (column, row) = ((int)((3_225_000 - world.MinX) / side), (int)((world.MaxY - 5_013_000) / side));
        var box = Tile(zoom, column, row, 4).Box;
        var pixel = side / 256;
        var random = new Random(zoom);
        var batch = new TestBatch();
        for (var i = 0; i < 600; i++)
        {
            var x = box.MinX + (((random.NextDouble() * 1100) - 38) * pixel);
            var y = box.MinY + (((random.NextDouble() * 1100) - 38) * pixel);
            var line = Walk(random, x, y, 40, pixel * (i % 5 == 0 ? 0.1 : 3));
            _ = (i % 3) switch
            {
                0 => batch.Add(
                    GeometryKind.Point,
                    [
                        [x, y],
                    ]
                ),
                1 => batch.Add(GeometryKind.Line, [line]),
                _ => batch.Add(
                    GeometryKind.Polygon,
                    [
                        [.. line, line[0], line[1]],
                    ]
                ),
            };
        }

        return (batch, column, row);
    }

    private static double[] Walk(Random random, double x, double y, int count, double step)
    {
        var line = new double[2 * count];
        for (var i = 0; i < line.Length; i += 2)
        {
            line[i] = x += (random.NextDouble() - 0.5) * step;
            line[i + 1] = y += (random.NextDouble() - 0.5) * step;
        }

        return line;
    }

    private static ReadOnlySpan<float> Ring(PixelBatch batch, int ring) =>
        batch.Xy[(batch.FirstVertex[ring] * 2)..(batch.FirstVertex[ring + 1] * 2)];

    private static double Area(ReadOnlySpan<float> ring)
    {
        double sum = 0;
        for (var i = 2; i < ring.Length; i += 2)
        {
            sum +=
                ((double)(ring[i - 2] - ring[0]) * (ring[i + 1] - ring[1]))
                - ((double)(ring[i] - ring[0]) * (ring[i - 1] - ring[1]));
        }

        return Math.Abs(sum) / 2;
    }

    private static double Distance(ReadOnlySpan<float> line, double x, double y)
    {
        var best = double.MaxValue;
        for (var i = 0; i + 3 < line.Length; i += 2)
        {
            double ax = line[i],
                ay = line[i + 1],
                dx = line[i + 2] - ax,
                dy = line[i + 3] - ay;
            var square = (dx * dx) + (dy * dy);
            var t = square == 0 ? 0 : Math.Clamp((((x - ax) * dx) + ((y - ay) * dy)) / square, 0, 1);
            best = Math.Min(best, Math.Sqrt(Math.Pow(ax + (t * dx) - x, 2) + Math.Pow(ay + (t * dy) - y, 2)));
        }

        return best;
    }
}
