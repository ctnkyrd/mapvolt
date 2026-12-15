using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A box of a request asks for the shape of a feature, and its edge belongs to it. A map asks for the box of the feature,
/// which is faster, and nothing is drawn where nothing is.
/// </summary>
public sealed class RequestBoxTests
{
    private static readonly Box _box = new(2, 2, 8, 8);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Asked> StartAsync(string type, params string[] shapes)
    {
        TestDatabase.ConnectionString();
        var rows = shapes.Select((shape, i) => $"({i + 1}, {shape})");
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.shapes;
            CREATE TABLE reader_tests.shapes (id int PRIMARY KEY, geom {type});
            INSERT INTO reader_tests.shapes VALUES {string.Join(", ", rows)};
            """
        );
        return await Asked.StartAsync(Layers.Layer("reader_tests.shapes", srid: type.Contains("3857") ? null : 3857));
    }

    /// <summary>The same box as a parameter and as a condition, and the rest with Not.</summary>
    private static async Task FindsAsync(Asked asked, Box box, string inside, string outside)
    {
        Assert.Equal(inside, await asked.IdsAsync(box: box));
        Assert.Equal(inside, await asked.IdsAsync(new InBox(box)));
        Assert.Equal(outside, await asked.IdsAsync(new Not(new InBox(box))));
    }

    [Fact]
    public async Task A_request_asks_for_the_shape_and_a_map_for_the_box()
    {
        await using var asked = await StartAsync(
            "geometry(Geometry, 3857)",
            "'SRID=3857;POLYGON((0 0, 10 0, 10 1, 1 1, 1 10, 0 10, 0 0))'", // an L around the box
            "NULL",
            "'SRID=3857;POLYGON EMPTY'",
            "'SRID=3857;POINT(5 5)'",
            "'SRID=3857;POINT(2 5)'", // on the edge
            "'SRID=3857;POINT(8 8)'", // on the corner
            "'SRID=3857;POINT(100 100)'",
            "'SRID=3857;LINESTRING(0 5, 10 5)'",
            "'SRID=3857;POLYGON((0 0, 10 0, 10 10, 0 10, 0 0))'" // around the box, and no line of it inside
        );

        await FindsAsync(asked, _box, inside: "4 5 6 8 9", outside: "1 3 7");
        Assert.Equal("2 4 5 6 8 9", await asked.IdsAsync(new Or([new InBox(_box), new IsNull("geom")])));
        Assert.Equal("5 8 9", await asked.IdsAsync(new InBox(new Box(0, 4, 3, 6)), _box)); // both boxes count
        var map = await Layers.ReadAsync(asked.Source, [asked.Map(_box)], ct: Ct);
        Assert.Equal([1, 4, 5, 6, 8, 9], map.Ids());
    }

    /// <summary>PostGIS keeps the box of a shape in 32 bits. At 4,800 km a point 0.2 m beside the edge has the same one.</summary>
    [Fact]
    public async Task A_point_beside_the_edge_is_outside_however_large_the_numbers_are()
    {
        await using var asked = await StartAsync(
            "geometry(Point, 3857)",
            "'SRID=3857;POINT(4800000 4800000)'",
            "'SRID=3857;POINT(4800000.2 4800000)'",
            "'SRID=3857;POINT(4799999.8 4800000)'"
        );

        await FindsAsync(asked, new Box(4700000, 4700000, 4800000, 4900000), inside: "1 3", outside: "2");
        Assert.Equal(
            3,
            (
                await Layers.ReadAsync(asked.Source, [asked.Map(new Box(4700000, 4700000, 4800000, 4900000))], ct: Ct)
            ).Rows
        );
    }

    [Fact]
    public async Task A_box_without_an_area_finds_what_it_touches()
    {
        await using var asked = await StartAsync(
            "geometry(Geometry, 3857)",
            "'SRID=3857;POINT(5 5)'",
            "'SRID=3857;LINESTRING(0 0, 10 10)'",
            "'SRID=3857;POLYGON((0 0, 10 0, 10 10, 0 10, 0 0))'",
            "'SRID=3857;POINT(5 9)'",
            "'SRID=3857;LINESTRING(0 6, 4 10)'"
        );

        await FindsAsync(asked, new Box(5, 5, 5, 5), inside: "1 2 3", outside: "4 5");
        await FindsAsync(asked, new Box(5, 0, 5, 9), inside: "1 2 3 4", outside: "5");
        await FindsAsync(asked, new Box(0, 9, 10, 9), inside: "2 3 4 5", outside: "1");
    }

    /// <summary>
    /// Shapes that are broken, rare or neither. None may end the request: the error would tell about a row. A polyhedral
    /// surface does it on PostGIS 3.4 and a line to infinity on every version, so they are not here.
    /// </summary>
    [Fact]
    public async Task Odd_shapes_give_an_answer_and_no_error()
    {
        (string Shape, bool IsInside)[] shapes =
        [
            ("'POLYGON((0 0, 10 10, 10 0, 0 10, 0 0))'", true), // crosses itself at 5 5
            ("'POLYGON((0 0, 5 5, 0 0, 0 0))'", true),
            ("'MULTIPOLYGON(((0 0, 6 0, 6 6, 0 6, 0 0)), ((3 3, 9 3, 9 9, 3 9, 3 3)))'", true),
            ("'POLYGON((0 0, 3 0, 3 3, 0 3, 0 0), (20 20, 21 20, 21 21, 20 20))'", true), // a hole outside
            ("ST_MakePoint('NaN', 'NaN')", false),
            ("ST_MakePoint('Infinity', 5)", false),
            ("'POINT Z(5 5 1)'", true),
            ("'POINT M(5 5 1)'", true),
            ("'POINT ZM(50 5 1 2)'", false),
            ("'GEOMETRYCOLLECTION(POINT(50 50), LINESTRING(0 0, 5 5))'", true),
            ("'GEOMETRYCOLLECTION(POINT(0 0), POINT(10 10))'", false),
            ("'CIRCULARSTRING(0 0, 5 5, 10 0)'", true), // the arc reaches the box, its chord does not
            ("'CIRCULARSTRING(0 1, 1 3, 10 1)'", true), // no point and no chord inside, only the arc
            ("'CURVEPOLYGON(CIRCULARSTRING(0 0, 5 5, 10 0, 5 -5, 0 0))'", true),
            ("'TIN(((0 0, 10 0, 0 10, 0 0)))'", true),
            ("'TRIANGLE((0 0, 3 0, 0 3, 0 0))'", false), // its box reaches the box, the triangle does not
            ("'POINT EMPTY'", false),
            ("'GEOMETRYCOLLECTION EMPTY'", false),
            ("'MULTIPOINT(5 5, 100 100)'", true),
        ];
        await using var asked = await StartAsync(
            "geometry",
            [.. shapes.Select(s => $"ST_SetSRID({s.Shape}::geometry, 3857)")]
        );
        string Ids(bool inside) =>
            string.Join(' ', shapes.Index().Where(s => s.Item.IsInside == inside).Select(s => s.Index + 1));

        await FindsAsync(asked, _box, Ids(true), Ids(false));
    }

    /// <summary>
    /// GEOS fails on a line to infinity, also on a row that the filter of the layer hides. So a shape beyond about 1e38
    /// is in no box. Not returns it, and the page names it as damaged.
    /// </summary>
    [Fact]
    public async Task A_line_to_infinity_is_in_no_box_and_gives_no_error()
    {
        await using var asked = await StartAsync(
            "geometry(LineString, 3857)",
            "ST_SetSRID(ST_MakeLine(ST_MakePoint('Infinity', 5), ST_MakePoint(0, 0)), 3857)",
            "ST_SetSRID(ST_MakeLine(ST_MakePoint('-Infinity', 5), ST_MakePoint(10, 5)), 3857)",
            "ST_SetSRID(ST_MakeLine(ST_MakePoint(5, 'Infinity'), ST_MakePoint(5, 0)), 3857)",
            "ST_SetSRID(ST_MakeLine(ST_MakePoint(5, '-Infinity'), ST_MakePoint(5, 10)), 3857)",
            "ST_SetSRID(ST_MakeLine(ST_MakePoint(0, 0), ST_MakePoint('NaN', 5)), 3857)",
            "ST_SetSRID(ST_MakeLine(ST_MakePoint(1e39, 5), ST_MakePoint(0, 5)), 3857)",
            "'SRID=3857;LINESTRING(5 5, 6 6)'"
        );

        await FindsAsync(asked, _box, inside: "7", outside: "1 2 3 4 5 6");
        Assert.Equal("7", await asked.IdsAsync(new Or([new InBox(_box), new InBox(new Box(-1, 4, 1, 6))]))); // 2 and 6 cross it

        var page = await Features.ReadAsync(asked.Source, asked.Page(new Not(new InBox(_box))));
        Assert.Equal((6, 0), (page.Skipped, page.FirstSkipped));
    }

    /// <summary>A type that does not name its SRID takes rows with any, or with none, also after the inspection.</summary>
    [Theory]
    [InlineData("geometry")]
    [InlineData("geometry(Point)")]
    public async Task A_column_without_an_SRID_in_its_type_can_be_asked(string type)
    {
        await using var asked = await StartAsync(type, "'SRID=3857;POINT(5 5)'", "'SRID=3857;POINT(50 5)'");
        await FindsAsync(asked, _box, inside: "1", outside: "2");

        await ReaderDatabase.RunAsync(
            "INSERT INTO reader_tests.shapes VALUES (3, 'POINT(6 6)'), (4, 'SRID=4326;POINT(7 70)')"
        );

        await FindsAsync(asked, _box, inside: "1 3", outside: "2 4");
    }

    /// <summary>50,000 points in a square of 1,000, of 500 kinds. The box holds a thousandth of them.</summary>
    [Fact]
    public async Task A_box_uses_the_spatial_index_beside_And_and_beside_Or()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.many_points;
            CREATE TABLE reader_tests.many_points (id int PRIMARY KEY, kind text, floors int, geom geometry(Point, 3857));
            INSERT INTO reader_tests.many_points
              SELECT i, 'k' || i % 500, i % 5, ST_SetSRID(ST_MakePoint((i * 7919) % 1000, (i * 104729) % 1009), 3857) FROM generate_series(1, 50000::bigint) i;
            CREATE INDEX points_geom ON reader_tests.many_points USING gist (geom);
            CREATE INDEX points_kind ON reader_tests.many_points (kind);
            ANALYZE reader_tests.many_points;
            """
        );
        var small = new InBox(new Box(100, 100, 130, 130));
        var kind = new Compare("kind", CompareOperator.Equal, "k7");

        var parameter = await PlanAsync(small.Box, null);
        var and = await PlanAsync(null, new AllOf([small, new Compare("floors", CompareOperator.Equal, 2L)]));
        var or = await PlanAsync(null, new Or([small, kind]));

        Assert.Contains("points_geom", parameter, StringComparison.Ordinal);
        Assert.Contains("points_geom", and, StringComparison.Ordinal);
        Assert.Contains("points_geom", or, StringComparison.Ordinal);
        Assert.Contains("points_kind", or, StringComparison.Ordinal);
    }

    /// <summary>The plans of a page and of a number, with the settings of our connections.</summary>
    private static async Task<string> PlanAsync(Box? box, RowFilter? filter)
    {
        var layer = Layers.Layer("reader_tests.many_points");
        await using var database = new Database(
            new SourceDefinition("city", "env:X", GeometryEncoding.Twkb, 1.1),
            _ => TestDatabase.ConnectionString(),
            new PostGisLimits()
        );
        await using var sources = ReaderDatabase.Sources();
        var facts = await sources.Get("city").InspectAsync(layer, Ct);
        await using var lease = await database.OpenAsync(Ct);
        var table = await new Catalog(lease.Connection, Ct).FindTableAsync(layer);
        var plans = new List<string>();
        foreach (
            var query in new[]
            {
                Features.Page(layer, facts, [], box: box, filter: filter),
                Features.Count(layer, facts, box, filter),
            }
        )
        {
            var built = MapQuery.Build(query, table, GeometryEncoding.Twkb)!;
            await using var command = new NpgsqlCommand("EXPLAIN " + built.Sql, lease.Connection);
            foreach (var value in built.Values)
            {
                command.Parameters.Add(value);
            }

            await using var reader = await command.ExecuteReaderAsync(Ct);
            var plan = new List<string>();
            while (await reader.ReadAsync(Ct))
            {
                plan.Add(reader.GetString(0));
            }

            plans.Add(string.Join('\n', plan));
        }

        // What both have in common: an index that only one of them uses is not found by the test.
        return string.Join(
            '\n',
            plans[0].Split('\n').Where(line => plans[1].Contains(Index(line), StringComparison.Ordinal))
        );

        static string Index(string line) =>
            line.Split(" on ").Last().Split(' ')[0].ToLower(CultureInfo.InvariantCulture);
    }
}
