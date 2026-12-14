using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

public sealed class InspectTests(ITestOutputHelper output)
{
    private static async Task<LayerFacts> InspectAsync(LayerDefinition layer)
    {
        await using var sources = ReaderDatabase.Sources();
        return await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken);
    }

    private static async Task<MapvoltException> RefuseAsync(LayerDefinition layer)
    {
        TestDatabase.ConnectionString();
        var error = await Assert.ThrowsAsync<MapvoltException>(() => InspectAsync(layer));
        Assert.NotEqual(ErrorKind.SourceUnavailable, error.Kind); // a second attempt would not help
        return error;
    }

    [Fact]
    public async Task A_table_gives_kind_key_rows_columns_and_extent()
    {
        var facts = await InspectAsync(Layers.Layer("reader_tests.roads"));

        Assert.Equal("EPSG:3857", facts.Crs.Id);
        Assert.Equal(GeometryKind.Line, facts.OnlyKind);
        Assert.Equal(["id"], facts.Key);
        Assert.True(facts.KeyIsUnique);
        Assert.Equal(5000, facts.EstimatedRows);
        Assert.Null(facts.PolygonsOverlap);
        Assert.Equal(
            [
                ("id", AttributeType.Int64),
                ("class", AttributeType.Text),
                ("lanes", AttributeType.Int32),
                ("tunnel", AttributeType.Boolean),
            ],
            facts.Columns.Select(c => (c.Name, c.Type))
        );
        Assert.Empty(facts.Warnings);

        // The rows reach from 1 1 to 5010.123 5005.456; 5% on each side are 250 m.
        var extent = facts.Extent!.Value;
        Assert.InRange(extent.MinX, -260, -240);
        Assert.InRange(extent.MaxX, 5250, 5270);
    }

    [Fact]
    public async Task A_table_that_was_never_analysed_is_a_warning_and_has_an_exact_extent()
    {
        var facts = await InspectAsync(Layers.Layer("reader_tests.never_analysed"));

        Assert.Equal("EPSG:4326", facts.Crs.Id);
        Assert.Equal(["code"], facts.Key);
        Assert.Equal(new Box(29, 36, 45, 41), facts.Extent);
        Assert.True(facts.EstimatedRows >= 0);
        Assert.Contains(facts.Warnings, w => w.Contains("no statistics", StringComparison.Ordinal));
        Assert.Contains(facts.Warnings, w => w.Contains("no spatial index", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_table_without_a_key_is_a_warning()
    {
        var facts = await InspectAsync(Layers.Layer("reader_tests.no_key"));

        Assert.Empty(facts.Key);
        Assert.False(facts.KeyIsUnique);
        Assert.Contains(facts.Warnings, w => w.Contains("no key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_partitioned_table_is_seen_as_a_whole()
    {
        var facts = await InspectAsync(Layers.Layer("reader_tests.parcels", geometry: "geom"));

        Assert.Equal(["district", "number"], facts.Key);
        Assert.Equal(GeometryKind.Polygon, facts.OnlyKind);
        Assert.Equal(100, facts.EstimatedRows);
        Assert.DoesNotContain(facts.Warnings, w => w.Contains("spatial index", StringComparison.Ordinal));
        Assert.DoesNotContain(facts.Columns, c => c.Name is "geom" or "centre");
    }

    [Theory]
    [InlineData("reader_tests.road_view", false)]
    [InlineData("reader_tests.road_view_untyped", false)]
    [InlineData("reader_tests.road_matview", true)]
    public async Task Views_find_their_SRID_and_extent(string table, bool hasColumnsOfTable)
    {
        var facts = await InspectAsync(Layers.Layer(table, key: hasColumnsOfTable ? null : ["id"]));

        Assert.Equal("EPSG:3857", facts.Crs.Id);
        Assert.Equal(["id"], facts.Key);
        Assert.InRange(facts.EstimatedRows, 1, 100_000);
        var right = facts.Extent!.Value.MaxX;
        output.WriteLine($"right edge {right}");
        if (hasColumnsOfTable)
        {
            // From the statistics: PostGIS makes their box a little larger than the rows, and we add 5%.
            Assert.InRange(right, 5010.123, 5010.123 * 1.06);
        }
        else
        {
            Assert.Equal(5010.123, right, 1e-9); // a view has no statistics: its rows are read
        }
    }

    [Fact]
    public async Task A_unique_index_counts_only_without_NULL()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.gaps CASCADE;
            CREATE TABLE reader_tests.gaps (a int UNIQUE, "B" text NOT NULL, c int NOT NULL, geom geometry(Point, 3857), UNIQUE ("B", c));
            INSERT INTO reader_tests.gaps VALUES (NULL, 'x', 1, NULL);
            CREATE UNIQUE INDEX ON reader_tests.gaps (c) WHERE c > 5;
            CREATE UNIQUE INDEX ON reader_tests.gaps (lower("B"));
            CREATE MATERIALIZED VIEW reader_tests.gaps_matview AS SELECT * FROM reader_tests.gaps;
            CREATE UNIQUE INDEX ON reader_tests.gaps_matview (a);
            """
        );

        Assert.Equal(["B", "c"], (await InspectAsync(Layers.Layer("reader_tests.gaps"))).Key);
        Assert.Empty((await InspectAsync(Layers.Layer("reader_tests.gaps_matview", srid: null))).Key);
        Assert.False((await InspectAsync(Layers.Layer("reader_tests.gaps", key: ["c"]))).KeyIsUnique);
        Assert.True((await InspectAsync(Layers.Layer("reader_tests.gaps", key: ["c", "B"]))).KeyIsUnique);
    }

    [Fact]
    public async Task A_foreign_table_is_read()
    {
        var layer = Layers.Layer("reader_tests.abroad");

        var facts = await InspectAsync(layer);
        var answer = await Layers.ReadAsync(layer, box: Layers.Everything);

        Assert.Equal("EPSG:3857", facts.Crs.Id);
        Assert.Equal(2, answer.Rows);
        Assert.Equal(2, answer.Shapes.Select(s => s.Key).Distinct().Count());
    }

    [Fact]
    public async Task Geography_is_refused_with_the_SQL_that_helps_and_the_SQL_works()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.places CASCADE;
            CREATE TABLE reader_tests.places (id int PRIMARY KEY, "where" geography(Point));
            INSERT INTO reader_tests.places SELECT i, ST_MakePoint(20 + i * 0.001, 40)::geography FROM generate_series(1, 20000) i;
            """
        );

        var error = await RefuseAsync(Layers.Layer("reader_tests.places"));

        Assert.Equal(ErrorKind.UnsupportedOperation, error.Kind);
        await ReaderDatabase.RunAsync(
            error.Message[error.Message.IndexOf("CREATE INDEX", StringComparison.Ordinal)..].TrimEnd('.')
                + "; ANALYZE reader_tests.places"
        );
        var box = new Box(29, 39, 29.0105, 41);
        var answer = await Layers.ReadAsync(
            Layers.Layer("reader_tests.places_map", key: ["id"]),
            box: box,
            tolerance: 1e-6
        );
        Assert.InRange(answer.Rows, 10, 12);
        var plan = await ReaderDatabase.ListAsync<string>(
            "EXPLAIN SELECT * FROM reader_tests.places_map WHERE geom && ST_MakeEnvelope(29, 39, 29.0105, 41)"
        );
        Assert.Contains(plan, line => line.Contains("Index", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Other_SRIDs_mixed_SRIDs_and_a_wrong_override_are_refused_with_a_way_out()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.turef, reader_tests.mixed;
            CREATE TABLE reader_tests.turef (id int, geom geometry(Point, 5254));
            CREATE TABLE reader_tests.mixed (id int, geom geometry);
            INSERT INTO reader_tests.mixed VALUES (1, 'SRID=3857;POINT(1 1)'), (2, 'SRID=4326;POINT(1 1)');
            """
        );

        var other = await RefuseAsync(Layers.Layer("reader_tests.turef"));
        Assert.Equal(ErrorKind.UnsupportedOperation, other.Kind);
        Assert.Contains("SRID 5254", other.Message, StringComparison.Ordinal);
        Assert.Contains("ST_Transform(\"geom\", 3857)", other.Message, StringComparison.Ordinal);
        Assert.Contains(
            "3857, 4326",
            (await RefuseAsync(Layers.Layer("reader_tests.mixed"))).Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "only replaces SRID 0",
            (await RefuseAsync(Layers.Layer("reader_tests.roads", srid: 4326))).Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task Names_that_do_not_exist_are_refused()
    {
        async Task Contains(LayerDefinition layer, string text) =>
            Assert.Contains(text, (await RefuseAsync(layer)).Message, StringComparison.Ordinal);

        await Contains(Layers.Layer("reader_tests.Roads"), "no table or view reader_tests.Roads");
        await Contains(Layers.Layer("roads"), "Write schema.table");
        await Contains(Layers.Layer("a.b.c"), "cannot be read");
        await Contains(Layers.Layer("reader_tests.roads", geometry: "shape"), "no column shape");
        await Contains(Layers.Layer("reader_tests.roads", geometry: "class"), "not a geometry");
        await Contains(Layers.Layer("reader_tests.parcels"), "geom or centre");
        await Contains(Layers.Layer("reader_tests.roads", key: ["nr"]), "no column nr");
        await Contains(Layers.Layer("reader_tests.roads", properties: ["id", "nr"]), "no column nr");
        await Contains(
            Layers.Layer("reader_tests.roads", filter: new Compare("nr", CompareOperator.Equal, 1L)),
            "no column nr"
        );
    }

    [Fact]
    public async Task A_bare_name_is_found_in_the_search_path_and_strange_names_are_quoted()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests."Yol ""A"".B; DROP TABLE roads";
            CREATE TABLE reader_tests."Yol ""A"".B; DROP TABLE roads" ("Sıra No" int PRIMARY KEY, "Ge""om" geometry(Point, 3857), "x' OR 1=1 --" text);
            INSERT INTO reader_tests."Yol ""A"".B; DROP TABLE roads" VALUES (7, 'SRID=3857;POINT(1 2)', 'ğüşiöçİ'';--');
            """
        );
        var layer = Layers.Layer(
            "\"Yol \"\"A\"\".B; DROP TABLE roads\"",
            filter: new Compare("x' OR 1=1 --", CompareOperator.Equal, "ğüşiöçİ';--")
        );
        await using var sources = ReaderDatabase.Sources(
            connection: new Npgsql.NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString())
            {
                SearchPath = "reader_tests,public",
            }.ConnectionString
        );
        var source = sources.Get("city");

        var ct = TestContext.Current.CancellationToken;
        var facts = await source.InspectAsync(layer, ct);
        var answer = await Layers.ReadAsync(source, [Layers.Query(layer, facts, Layers.Everything)], ct: ct);

        Assert.Equal(["Sıra No"], facts.Key);
        Assert.Equal([7], answer.Ids());
        Assert.Equal([5000L], await ReaderDatabase.ListAsync<long>("SELECT count(*) FROM reader_tests.roads"));
    }
}
