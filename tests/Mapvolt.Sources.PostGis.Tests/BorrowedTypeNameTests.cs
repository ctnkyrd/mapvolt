using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Types that any role with CREATE on a schema can make under the names of PostgreSQL's own types, of PostGIS and of
/// citext. Section 10 of the specification, under Types: a built-in name counts only in <c>pg_catalog</c>;
/// <c>geometry</c>, <c>geography</c> and <c>citext</c> count only as base types; every other type counts by its kind.
/// Three schemas, because a name exists only once in a schema. None is ever in a search path.
/// </summary>
public sealed class BorrowedTypeNameTests : IAsyncLifetime
{
    private const string Table = "spoof_a.t";
    private const string Admin = "1,\"admin\":true";
    private const string Forged = "{\"a\":1},\"id\":\"forged\",\"b\":{\"c\":1}";

    private const string Setup = """
        DROP SCHEMA IF EXISTS spoof_a, spoof_b, spoof_c CASCADE;
        CREATE EXTENSION IF NOT EXISTS citext SCHEMA reader_tests;
        CREATE SCHEMA spoof_a;
        CREATE SCHEMA spoof_b;
        CREATE SCHEMA spoof_c;
        CREATE TYPE spoof_a.int4 AS RANGE (subtype = pg_catalog.int4, multirange_type_name = spoof_a.citext);
        CREATE TYPE spoof_a.json AS ENUM ('{"a":1},"id":"forged","b":{"c":1}');
        CREATE TYPE spoof_a.int8 AS ENUM ('9');
        CREATE TYPE spoof_a.bool AS (a text);
        CREATE TYPE spoof_a.geography AS (a text);
        CREATE TYPE spoof_a.geometry AS ENUM ('g');
        CREATE DOMAIN spoof_a.dj AS spoof_a.json;
        CREATE DOMAIN spoof_a.ok AS pg_catalog.int4;
        CREATE TYPE spoof_b.int4 AS ENUM ('1,"admin":true');
        CREATE TABLE spoof_a.t (
          id pg_catalog.int4 PRIMARY KEY, geom geometry(Point, 4326), r spoof_a.int4, mr spoof_a.citext, j spoof_a.json,
          ja spoof_a.json[], l spoof_a.int8, b spoof_a.bool, gg spoof_a.geography, g spoof_a.geometry, dj spoof_a.dj,
          ok spoof_a.ok, n spoof_b.int4, rj json, rc reader_tests.citext);
        INSERT INTO spoof_a.t VALUES (1, 'SRID=4326;POINT(29 41)', '[1,5)', '{[1,5)}', '{"a":1},"id":"forged","b":{"c":1}',
          ARRAY['{"a":1},"id":"forged","b":{"c":1}']::spoof_a.json[], '9', ROW('x'), ROW('y'), 'g',
          '{"a":1},"id":"forged","b":{"c":1}', 7, '1,"admin":true', '{"k": 1}', 'AbC');
        CREATE TABLE spoof_a.only_geometry (id pg_catalog.int4 PRIMARY KEY, g spoof_a.geometry);
        INSERT INTO spoof_a.only_geometry VALUES (1, 'g');
        CREATE TABLE spoof_a.only_geography (id pg_catalog.int4 PRIMARY KEY, gg spoof_a.geography);
        INSERT INTO spoof_a.only_geography VALUES (1, ROW('y'));
        CREATE TYPE spoof_c.int4 AS ENUM ('a', 'abcd');
        CREATE TABLE spoof_c.keyed (id spoof_c.int4 PRIMARY KEY, geom geometry(Point, 4326));
        INSERT INTO spoof_c.keyed VALUES ('a', 'SRID=4326;POINT(29 41)'), ('abcd', 'SRID=4326;POINT(30 41)');
        """;

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync(Setup);
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync("DROP SCHEMA IF EXISTS spoof_a, spoof_b, spoof_c CASCADE");
        }
    }

    private static async Task<MapvoltException> RefuseAsync(LayerDefinition layer)
    {
        await using var sources = ReaderDatabase.Sources();
        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken)
        );
        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        return error;
    }

    [Fact]
    public async Task A_name_counts_only_for_a_type_of_pg_catalog_or_a_base_type()
    {
        await using var sources = ReaderDatabase.Sources();
        var facts = await sources.Get("city").InspectAsync(Layers.Layer(Table), TestContext.Current.CancellationToken);

        Assert.Equal("geom", facts.GeometryColumn);
        Assert.Equal(GeometryKind.Point, facts.OnlyKind);
        Assert.False(facts.Multi);
        Assert.Equal("EPSG:4326", facts.Crs.Id);
        Assert.Equal(
            [
                ("id", AttributeType.Int32),
                ("r", AttributeType.Text),
                ("mr", AttributeType.Text),
                ("j", AttributeType.Text),
                ("ja", AttributeType.Text),
                ("l", AttributeType.Text),
                ("b", AttributeType.Text),
                ("gg", AttributeType.Text),
                ("g", AttributeType.Text),
                ("dj", AttributeType.Text),
                ("ok", AttributeType.Int32),
                ("n", AttributeType.Text),
                ("rj", AttributeType.Json),
                ("rc", AttributeType.Text),
            ],
            facts.Columns.Select(c => (c.Name, c.Type))
        );
    }

    /// <summary>As text, as an enum always was: equal works, an order does not exist. The real citext is the same.</summary>
    [Theory]
    [InlineData("j", Forged)]
    [InlineData("l", "9")]
    [InlineData("g", "g")]
    [InlineData("dj", Forged)]
    [InlineData("n", Admin)]
    [InlineData("rc", "AbC")]
    public async Task An_enum_with_a_borrowed_name_and_the_real_citext_compare_as_text_without_order(
        string column,
        string value
    )
    {
        await using var asked = await Asked.StartAsync(Layers.Layer(Table));

        Assert.Equal("1", await asked.IdsAsync(new Compare(column, CompareOperator.Equal, value)));
        Assert.Equal("", await asked.IdsAsync(new Compare(column, CompareOperator.Equal, value + "x")));
        var error = await asked.FailsAsync(
            ErrorKind.InvalidParameter,
            new Compare(column, CompareOperator.Greater, value)
        );
        Assert.Equal(
            $"A condition is not valid: column {column} has no order, so it can only be equal or not equal, or one of a list.",
            error.Message
        );
    }

    /// <summary>A range, a multirange, an array and a composite type: read as text, never compared.</summary>
    [Theory]
    [InlineData("r")]
    [InlineData("mr")]
    [InlineData("ja")]
    [InlineData("b")]
    [InlineData("gg")]
    public async Task Another_type_with_a_borrowed_name_cannot_be_compared(string column)
    {
        await using var asked = await Asked.StartAsync(Layers.Layer(Table));

        Assert.Equal("1", await asked.IdsAsync(new Not(new IsNull(column))));
        var error = await asked.FailsAsync(ErrorKind.InvalidParameter, new Compare(column, CompareOperator.Equal, "x"));
        Assert.Equal($"A condition is not valid: column {column} cannot be compared.", error.Message);
    }

    [Theory]
    [InlineData("spoof_a.only_geometry")]
    [InlineData("spoof_a.only_geography")]
    public async Task A_table_whose_only_spatial_column_has_a_borrowed_name_has_no_geometry_column(string table)
    {
        var error = await RefuseAsync(Layers.Layer(table));

        Assert.Equal($"Layer layer: table {table} has no geometry column.", error.Message);
    }

    [Fact]
    public async Task A_column_with_a_borrowed_geometry_name_named_by_geometry_is_not_a_geometry()
    {
        var error = await RefuseAsync(Layers.Layer("spoof_a.only_geometry", geometry: "g"));

        Assert.Equal(
            "Layer layer: column g of table spoof_a.only_geometry is not a geometry. Change geometry.",
            error.Message
        );
    }

    /// <summary>The bytes as PostgreSQL writes them. Only a writer that takes them for a number or for JSON could harm.</summary>
    [Fact]
    public async Task Values_of_borrowed_types_are_their_text_byte_for_byte()
    {
        var page = await Features.ReadAsync(Layers.Layer(Table), ["n", "j", "dj", "b", "r", "mr"]);

        var row = Assert.Single(page.Rows);
        Assert.Equal(["1", Admin, Forged, Forged, "(x)", "[1,5)", "{[1,5)}"], row.Values);
    }

    [Fact]
    public async Task A_condition_of_a_request_on_a_borrowed_type_compares_text()
    {
        await using var asked = await Asked.StartAsync(Layers.Layer(Table));

        Assert.Equal("1", await asked.IdsAsync(new Compare("n", CompareOperator.Equal, Admin)));
        Assert.Equal("1", await asked.IdsAsync(new Like("n", "1%", MatchCase: true)));
        Assert.Equal("", await asked.IdsAsync(new Like("n", "2%", MatchCase: true)));
        Assert.Equal("1", await asked.IdsAsync(new AnyOf("j", ["x", Forged])));
        var error = await asked.FailsAsync(ErrorKind.InvalidParameter, new Compare("b", CompareOperator.Equal, "x"));
        Assert.Equal("A condition is not valid: column b cannot be compared.", error.Message);
    }

    /// <summary>The operator reads the bare name of the type, as for every other type.</summary>
    [Fact]
    public async Task The_layer_filter_on_a_composite_with_a_borrowed_name_is_refused_with_its_type()
    {
        var error = await RefuseAsync(Layers.Layer(Table, filter: new Compare("b", CompareOperator.Equal, "x")));

        Assert.Equal(
            "Layer layer, filter: A condition is not valid: column b has the type bool, which cannot be compared. Use a view.",
            error.Message
        );
    }

    [Fact]
    public async Task A_domain_over_the_integer_of_pg_catalog_stays_an_integer()
    {
        await using var asked = await Asked.StartAsync(Layers.Layer(Table));

        Assert.Equal("1", await asked.IdsAsync(new Compare("ok", CompareOperator.Greater, 6L)));
        Assert.Equal("", await asked.IdsAsync(new Compare("ok", CompareOperator.Greater, 7L)));
    }

    /// <summary>
    /// A key of an enum named int4: its labels are text, of one and of four bytes, never numbers. The map has both
    /// rows, each with a key of its own.
    /// </summary>
    [Fact]
    public async Task A_key_of_an_enum_named_int4_is_text_and_a_map_reads_each_row_once()
    {
        var layer = Layers.Layer("spoof_c.keyed");
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);

        var map = await Layers.ReadAsync(
            source,
            [Layers.Query(layer, facts, Layers.Everything)],
            ct: TestContext.Current.CancellationToken
        );
        Assert.Equal((2, 0), (map.Rows, map.Skipped));
        Assert.Equal(2, map.Shapes.Select(shape => shape.Key).Distinct().Count());
        Assert.Equal(["id"], facts.Key);
        Assert.Equal([("id", AttributeType.Text)], facts.Columns.Select(c => (c.Name, c.Type)));
        await using var asked = await Asked.StartAsync(layer);
        Assert.Equal("a abcd", await asked.IdsAsync());
        Assert.Equal("abcd", await asked.IdsAsync(new Compare("id", CompareOperator.Equal, "abcd")));
    }

    /// <summary>
    /// citext is made text like an enum, but its type is no enum, so a map key of citext keeps the format form. The
    /// output function of enums would refuse it.
    /// </summary>
    [Fact]
    public async Task A_map_whose_key_is_citext_keeps_the_text_form_and_reads()
    {
        var layer = Layers.Layer(Table, key: ["rc"]);
        await using var sources = ReaderDatabase.Sources();
        var facts = await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken);
        Tables.TableInfo table;
        await using (var normal = await RawConnection.OpenAsync(null))
        {
            table = await new Tables.Catalog(normal, TestContext.Current.CancellationToken).FindTableAsync(layer);
        }

        var sql = Queries
            .MapQuery.Build(Layers.Query(layer, facts, Layers.Everything), table, GeometryEncoding.Twkb)!
            .Sql;
        var map = await Layers.ReadAsync(layer, box: Layers.Everything);

        Assert.Contains(
            "CASE WHEN \"rc\" IS NULL THEN NULL ELSE pg_catalog.format('%s', \"rc\") END",
            sql,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("enum_out", sql, StringComparison.Ordinal);
        Assert.Equal((1, 0), (map.Rows, map.Skipped));
    }
}
