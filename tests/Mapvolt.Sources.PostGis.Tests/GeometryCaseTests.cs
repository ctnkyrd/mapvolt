using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Section 4 of the specification, column "Map", against PostGIS.</summary>
public sealed class GeometryCaseTests
{
    private static async Task CreateAsync(string type, params string[] rows)
    {
        TestDatabase.ConnectionString();
        var values = string.Join(", ", rows.Select((row, i) => $"({i + 1}, {row})"));
        await ReaderDatabase.RunAsync(
            $"DROP TABLE IF EXISTS reader_tests.cases CASCADE; CREATE TABLE reader_tests.cases (id int PRIMARY KEY, geom {type});"
                + $"INSERT INTO reader_tests.cases VALUES {values}"
        );
    }

    private static Task<Layers.Answer> ReadAsync(
        GeometryEncoding transfer,
        int? srid = null,
        Box? box = null,
        double tolerance = 0.005
    ) =>
        Layers.ReadAsync(Layers.Layer("reader_tests.cases", srid: srid), transfer, box ?? Layers.Everything, tolerance);

    [Theory]
    [InlineData(GeometryEncoding.Twkb)]
    [InlineData(GeometryEncoding.Wkb)]
    public async Task NULL_and_empty_geometries_are_not_drawn(GeometryEncoding transfer)
    {
        await CreateAsync(
            "geometry(Geometry, 3857)",
            "NULL",
            "'SRID=3857;POLYGON EMPTY'",
            "'SRID=3857;GEOMETRYCOLLECTION EMPTY'",
            "'SRID=3857;POINT(1 2)'"
        );

        var answer = await ReadAsync(transfer);

        Assert.Equal([4], answer.Ids());
        Assert.Equal(0, answer.Skipped);
    }

    /// <summary>A collection that would lose a part counts as a surface too: its point alone would look complete.</summary>
    [Theory]
    [InlineData(GeometryEncoding.Twkb)]
    [InlineData(GeometryEncoding.Wkb)]
    public async Task Surfaces_are_counted_and_do_not_stop_the_map(GeometryEncoding transfer)
    {
        await CreateAsync(
            "geometry(GeometryZ, 3857)",
            "'SRID=3857;TIN Z(((0 0 0, 1 1 0, 1 0 0, 0 0 0)))'",
            "'SRID=3857;TRIANGLE Z((0 0 0, 1 1 0, 1 0 0, 0 0 0))'",
            "'SRID=3857;POLYHEDRALSURFACE Z(((0 0 0, 1 1 0, 1 0 0, 0 0 0)))'",
            "'SRID=3857;POINT Z(1 2 3)'",
            "'SRID=3857;GEOMETRYCOLLECTION Z(POINT Z(5 6 7), TIN Z(((0 0 0, 1 1 0, 1 0 0, 0 0 0))))'"
        );

        var answer = await ReadAsync(transfer);

        Assert.Equal(5, answer.Rows);
        Assert.Equal(4, answer.Skipped);
        Assert.Equal([4], answer.Ids());
    }

    [Fact]
    public async Task Curves_become_lines_no_farther_from_the_arc_than_the_tolerance()
    {
        // Half a circle of radius 100 around 0 0, and types that are curves without an arc.
        await CreateAsync(
            "geometry(Geometry, 3857)",
            "'SRID=3857;CIRCULARSTRING(-100 0, 0 100, 100 0)'",
            "'SRID=3857;COMPOUNDCURVE((0 0, 1 1))'",
            "'SRID=3857;CURVEPOLYGON(CIRCULARSTRING(-100 0, 0 100, 100 0, 0 -100, -100 0))'",
            "'SRID=3857;MULTISURFACE(((0 0, 1 1, 1 0, 0 0)))'",
            "'SRID=3857;GEOMETRYCOLLECTION(COMPOUNDCURVE((0 0, 1 1)), POINT(1 1))'"
        );

        foreach (var transfer in new[] { GeometryEncoding.Twkb, GeometryEncoding.Wkb })
        {
            var answer = await ReadAsync(transfer, tolerance: 0.5);

            Assert.Equal([1, 2, 3, 4, 5], answer.Ids());
            Assert.Equal(0, answer.Skipped);
            foreach (var shape in answer.Shapes.Where(s => s.Id() is 1 or 3))
            {
                Assert.Equal(shape.Id() == 1 ? GeometryKind.Line : GeometryKind.Polygon, shape.Kind);
                var xy = shape.Parts[0][0];
                Assert.InRange(xy.Length / 2, 8, 200);
                for (var i = 2; i < xy.Length; i += 2)
                {
                    // Deviation of the arc, plus the rounding of both ends.
                    var middle = Math.Sqrt(
                        Math.Pow((xy[i] + xy[i - 2]) / 2, 2) + Math.Pow((xy[i + 1] + xy[i - 1]) / 2, 2)
                    );
                    Assert.InRange(middle, 100 - 0.5 - 0.75, 100 + 0.75);
                }
            }
        }
    }

    [Fact]
    public async Task Rings_are_turned_whatever_their_stored_direction()
    {
        const string shell = "(0 0, 10 0, 10 10, 0 10, 0 0)",
            shellBack = "(0 0, 0 10, 10 10, 10 0, 0 0)",
            hole = "(2 2, 4 2, 4 4, 2 4, 2 2)",
            holeBack = "(2 2, 2 4, 4 4, 4 2, 2 2)";
        await CreateAsync(
            "geometry(Polygon, 3857)",
            $"'SRID=3857;POLYGON({shell}, {hole})'",
            $"'SRID=3857;POLYGON({shell}, {holeBack})'",
            $"'SRID=3857;POLYGON({shellBack}, {hole})'",
            $"'SRID=3857;POLYGON({shellBack}, {holeBack})'"
        );

        foreach (var transfer in new[] { GeometryEncoding.Twkb, GeometryEncoding.Wkb })
        {
            var answer = await ReadAsync(transfer);

            Assert.Equal(4, answer.Shapes.Count);
            Assert.All(answer.Shapes, shape =>
            {
                Assert.Equal([0, 0, 10, 0, 10, 10, 0, 10, 0, 0], shape.Parts[0][0]);
                Assert.Equal([2, 2, 2, 4, 4, 4, 4, 2, 2, 2], shape.Parts[0][1]);
            });
        }
    }

    [Fact]
    public async Task A_mixed_collection_gives_one_feature_per_kind_with_the_rule_of_its_row()
    {
        await CreateAsync(
            "geometry(GeometryCollection, 3857)",
            "'SRID=3857;GEOMETRYCOLLECTION(POINT(1 1), POLYGON((0 0, 1 0, 1 1, 0 0)), LINESTRING(0 0, 5 5), "
                + "GEOMETRYCOLLECTION(MULTIPOINT(2 2, 3 3), LINESTRING(6 6, 7 7)))'"
        );

        var answer = await ReadAsync(GeometryEncoding.Twkb);

        Assert.Equal([GeometryKind.Point, GeometryKind.Line, GeometryKind.Polygon], answer.Shapes.Select(s => s.Kind));
        Assert.Equal([3, 2, 1], answer.Shapes.Select(s => s.Parts.Length));
        Assert.Single(answer.Shapes.Select(s => s.Key).Distinct());
        Assert.Equal(1, answer.Rows);
    }

    [Fact]
    public async Task Coordinates_that_are_not_finite_or_too_large_skip_the_row()
    {
        await CreateAsync(
            "geometry(LineString, 3857)",
            "ST_SetSRID(ST_MakeLine(ST_MakePoint(0, 0), ST_MakePoint(2e9, 5)), 3857)",
            "ST_SetSRID(ST_MakeLine(ST_MakePoint(0, 0), ST_MakePoint('Infinity', 5)), 3857)",
            "ST_SetSRID(ST_MakeLine(ST_MakePoint(0, 0), ST_MakePoint(5, 5)), 3857)"
        );

        foreach (var transfer in new[] { GeometryEncoding.Twkb, GeometryEncoding.Wkb })
        {
            var answer = await ReadAsync(transfer);

            Assert.Equal([3], answer.Ids());
            Assert.Equal(answer.Rows - 1, answer.Skipped);
            Assert.True(answer.Skipped >= 1);
        }
    }

    [Fact]
    public async Task SRID_0_needs_the_override_and_the_box_still_matches()
    {
        await CreateAsync("geometry", "'POINT(29 41)'", "'POINT(45 36)'");
        await using var sources = ReaderDatabase.Sources();

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources
                .Get("city")
                .InspectAsync(Layers.Layer("reader_tests.cases"), TestContext.Current.CancellationToken)
        );
        Assert.Contains("Set srid for this layer", error.Message, StringComparison.Ordinal);

        var answer = await ReadAsync(GeometryEncoding.Twkb, srid: 4326, box: new Box(28, 40, 30, 42), tolerance: 1e-6);
        Assert.Equal([1], answer.Ids());
    }

    /// <summary>7 decimals are about 1 cm in degrees. Below that the request reads WKB (section 4).</summary>
    [Fact]
    public async Task A_map_that_needs_more_than_7_decimals_reads_WKB()
    {
        await CreateAsync("geometry(Point, 4326)", "'SRID=4326;POINT(29.123456789012345 41.5)'");

        var exact = await ReadAsync(GeometryEncoding.Twkb, tolerance: 1e-9);
        var rounded = await ReadAsync(GeometryEncoding.Twkb, tolerance: 1e-7);

        Assert.Equal(29.123456789012345, exact.Shapes[0].Parts[0][0][0]);
        Assert.Equal(29.1234568, rounded.Shapes[0].Parts[0][0][0]);
    }
}
