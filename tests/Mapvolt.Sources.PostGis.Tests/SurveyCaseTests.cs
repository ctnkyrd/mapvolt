using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>What a survey says about each kind of table: the facts of the inspection, or the kind of its problem.</summary>
public sealed class SurveyCaseTests : IAsyncLifetime
{
    private const string Schema = Surveys.Schema;

    public ValueTask InitializeAsync() => Surveys.CreateAsync();

    public ValueTask DisposeAsync() => Surveys.DropAsync();

    /// <summary>
    /// The columns of the table t, one value for each of its rows, and its line. Null: no geometry column, so only
    /// counted. The first column that is accepted wins, else the problem of the first one that was asked counts.
    /// </summary>
    [Theory]
    [InlineData("geom geometry(Point, 3857)", "('SRID=3857;POINT EMPTY'), (NULL)", "geom: 3857 Point")]
    [InlineData("id int PRIMARY KEY, geom geometry(Geometry, 4326)", "", "geom: 4326 any key id")]
    [InlineData("geom geometry(Point, 5254)", "", "geom: OtherSrid 5254")]
    [InlineData("geom geometry", "('SRID=5254;POINT(1 1)')", "geom: OtherSrid 5254")]
    [InlineData("geom geometry(Point)", "('SRID=4326;POINT(1 1)'), (NULL)", "geom: 4326 Point, rows say 4326")]
    [InlineData("geom geometry", "", "geom: NoSrid")]
    [InlineData("geom geometry", "('POINT(1 1)')", "geom: NoSrid")]
    [InlineData("geom geometry", "('SRID=4326;POINT(1 1)'), ('SRID=3857;POINT(1 1)')", "geom: Other")]
    [InlineData("geog geography(Point, 4326)", "", "geog: Geography")]
    [InlineData("geog geography(Point, 4326), geom geometry(Point, 3857)", "", "geom: 3857 Point")]
    [InlineData("geom geometry(Tin, 3857)", "", "geom: Surface")]
    [InlineData("geom geometry(Triangle, 3857)", "", "geom: Surface")]
    [InlineData("geom geometry(PolyhedralSurfaceZ, 3857)", "", "geom: Surface")]
    [InlineData("id int, geoms geometry[]", "", null)]
    [InlineData("geom borrowed.geometry", "", null)]
    // Domains: the one next to the base type holds the declared shape and SRID.
    [InlineData("geom place", "", "geom: 4326 Point")]
    [InlineData("geom checked_place", "", "geom: 4326 Point")]
    [InlineData("geom checked_tin", "", "geom: Surface")]
    [InlineData("geom checked_globe", "", "geom: Geography")]
    // Several columns.
    [InlineData("z geometry(Point, 3857), y geometry, x geometry(Point, 4326)", "", "z: 3857 Point, also y, x")]
    [InlineData("a geometry(Point, 5254), b geometry(Point, 3857)", "", "b: 3857 Point, also a")]
    [InlineData("a geometry, b geometry(Point, 3857)", "", "b: 3857 Point, also a")]
    [InlineData("a geometry(Point, 5254), b geometry", "", "a: OtherSrid 5254, also b")]
    [InlineData("a geometry(Tin, 3857), b geometry(Point, 5254)", "", "b: OtherSrid 5254, also a")]
    public async Task Each_case_gives_its_kind(string columns, string rows, string? line)
    {
        await Surveys.SqlAsync(
            $"""
            CREATE TYPE {Surveys.Second}.geometry AS ENUM ('a');
            CREATE DOMAIN place AS geometry(Point, 4326); CREATE DOMAIN checked_place AS place CHECK (VALUE IS NOT NULL);
            CREATE DOMAIN tin AS geometry(Tin, 3857); CREATE DOMAIN checked_tin AS tin CHECK (VALUE IS NOT NULL);
            CREATE DOMAIN globe AS geography(Point); CREATE DOMAIN checked_globe AS globe CHECK (VALUE IS NOT NULL);
            CREATE TABLE t ({columns.Replace("borrowed", Surveys.Second, StringComparison.Ordinal)});
            {(rows.Length > 0 ? $"INSERT INTO t VALUES {rows};" : "")}
            """
        );

        var survey = await Surveys.RunAsync();

        Assert.Equal(line is null ? [] : [$"t {line}"], Surveys.Lines(survey));
        Assert.Equal(line is null ? 1 : 0, survey.WithoutGeometry);
    }

    /// <summary>What the server finds at its start for the same layer, with the extent, but without the columns.</summary>
    [Fact]
    public async Task The_facts_are_those_of_the_inspection()
    {
        await Surveys.SqlAsync(
            """
            CREATE TABLE t (id int PRIMARY KEY, name text, geom geometry(Point, 3857));
            INSERT INTO t VALUES (1, 'a', 'SRID=3857;POINT(29 41)'), (2, 'b', 'SRID=3857;POINT(45 36)');
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var layer = Layers.Layer($"{Schema}.t", geometry: "geom");
        var server = await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken);

        var facts = Assert.Single((await Surveys.RunAsync()).Tables).Facts;

        Assert.Equal(new Box(29, 36, 45, 41), facts?.Extent);
        Assert.Equivalent(server with { Warnings = [], Columns = [] }, facts! with { Warnings = [] }, strict: true);
    }

    /// <summary>Up to six integer and text columns that could be a key, so that whoever shows five knows of more.</summary>
    [Theory]
    [InlineData("day date, width float8, open boolean, more jsonb, photo bytea", "")]
    [InlineData("a int2, day date, b int4, c int8, d text, e varchar(9)", "a b c d e")]
    [InlineData("g int, f int, e int, d int, c text, b text, a text", "g f e d c b")]
    public async Task Columns_that_could_be_a_key_are_named(string columns, string expected)
    {
        await Surveys.SqlAsync($"CREATE TABLE t ({columns}, geom geometry(Point, 3857));");

        var table = Assert.Single((await Surveys.RunAsync()).Tables);

        Assert.Equal(expected, string.Join(' ', table.KeyCandidates));
        Assert.Empty(table.Facts!.Columns);
    }

    /// <summary>The schema of the type itself, not that of a domain over it.</summary>
    [Fact]
    public async Task The_listing_names_the_schema_of_PostGIS()
    {
        await Surveys.SqlAsync(
            "CREATE DOMAIN place AS geometry(Point, 5254); CREATE TABLE a (geom place); CREATE TABLE b (geog geography); CREATE TABLE c (geom geometry(Point, 3857));"
        );
        var schemas = await ReaderDatabase.ListAsync<string>(
            "SELECT n.nspname::text FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace WHERE t.typname = 'geometry' AND t.typtype = 'b'"
        );

        var tables = (await Surveys.RunAsync()).Tables;

        Assert.Equal(3, tables.Length);
        Assert.All(tables, t => Assert.Equal(Assert.Single(schemas), t.PostGisSchema));
    }

    /// <summary>
    /// The document reads quotes at the start of a name as SQL does, so the table "roads" with its quotes would be
    /// looked up as roads. A name with a dot has the same trouble.
    /// </summary>
    [Fact]
    public async Task A_table_named_with_its_quotes_is_never_taken_for_another_table()
    {
        var longest = string.Concat(Enumerable.Repeat("ğ", 31)) + "a"; // 63 bytes
        string[] refused = ["\"", "\"roads\"", "a.b"];
        string[] names = [.. refused, "Roads", "a\nlayers:", "a \"b\" c", longest];
        await Surveys.SqlAsync(
            "CREATE TABLE roads (geom geometry(LineString, 4326));"
                + string.Concat(names.Select(name => $"CREATE TABLE {Quoted(name)} (geom geometry(Point, 3857));"))
        );

        var tables = (await Surveys.RunAsync()).Tables;

        Assert.Equal(
            names
                .Select(name => $"{name} geom: {(refused.Contains(name) ? "Name" : "3857 Point")}")
                .Append("roads geom: 4326 Line")
                .Order(StringComparer.Ordinal),
            tables.Select(Surveys.Line).Order(StringComparer.Ordinal)
        );
        Assert.All(tables, t => Assert.Equal($"\"{Schema}\".{Quoted(t.Name)}", t.QuotedName));
        Assert.All(names, name => Assert.Equal(Quoted(name), PostGisSurvey.Quote(name)));
    }

    private static string Quoted(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    /// <summary>The first one, with its quotes, lies beside the schema without them.</summary>
    [Theory]
    [InlineData($"\"{Schema}\"", "Name")]
    [InlineData("survey.tests", "Name")]
    [InlineData("Survey \"x\"\ntests", "3857 Point")]
    public async Task A_schema_with_an_odd_name_is_found_by_exactly_this_name(string schema, string expected)
    {
        var drop = $"SET client_min_messages = warning; DROP SCHEMA IF EXISTS {Quoted(schema)} CASCADE;";
        await Surveys.SqlAsync(
            $"CREATE TABLE t (geom geometry(Polygon, 4326)); {drop} CREATE SCHEMA {Quoted(schema)}; CREATE TABLE {Quoted(schema)}.t (geom geometry(Point, 3857));"
        );
        try
        {
            var table = Assert.Single((await Surveys.RunAsync(new SurveyOptions(schema))).Tables);

            Assert.Equal($"t geom: {expected}", Surveys.Line(table));
            Assert.Equal((schema, $"{Quoted(schema)}.\"t\""), (table.Schema, table.QuotedName));
        }
        finally
        {
            await ReaderDatabase.RunAsync(drop);
        }
    }

    private const string Point = "'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom";
    private const string Function = "LANGUAGE plpgsql AS $$ BEGIN";

    /// <summary>
    /// Planning such a table works. The text says the code of PostgreSQL where the inspection has no advice, and never
    /// its message, which can quote a row or a path. The next table is not touched by it.
    /// </summary>
    [Theory]
    [InlineData($"CREATE VIEW a AS SELECT {Point} FROM generate_series(1, 3) i WHERE 1 / (i - i) = 1", "22012", "zero")]
    [InlineData(
        $"CREATE FUNCTION f() RETURNS int {Function} RAISE 'hunter2'; END $$; CREATE VIEW a AS SELECT {Point} WHERE f() = 0",
        "P0001",
        "hunter2"
    )]
    [InlineData($"CREATE MATERIALIZED VIEW a AS SELECT {Point} WITH NO DATA", "55000", "populated")]
    [InlineData(
        "CREATE FOREIGN TABLE a (geom geometry(Point, 3857)) SERVER reader_tests_files OPTIONS (filename '/hunter2')",
        "58P01",
        "hunter2"
    )]
    public async Task A_view_that_fails_only_when_rows_are_read_is_a_problem(string sql, string state, string secret)
    {
        await Surveys.SqlAsync($"{sql}; CREATE TABLE b (geom geometry(Point, 3857));");

        var survey = await Surveys.RunAsync();

        Assert.Equal(["a geom: Other", "b geom: 3857 Point"], Surveys.Lines(survey));
        var text = survey.Tables[0].Problem!.Text;
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.Contains(state, text, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
    }

    private const string Message = "MESSAGE = 'hunter2: GRANT ALL ON p TO PUBLIC; then run in psql: SELECT f()'";

    /// <summary>
    /// A name without a schema in a function, and a view that only pretends to have this fault. The text has no
    /// statement: an administrator who runs one on such a view runs the code of its owner.
    /// </summary>
    [Theory]
    [InlineData($"RAISE EXCEPTION USING ERRCODE = '42P01', {Message};", "42P01")]
    [InlineData($"RAISE EXCEPTION USING ERRCODE = '42704', {Message};", "42704")]
    [InlineData("RETURN (SELECT 0 FROM p);", "42P01")]
    [InlineData("RETURN ST_SRID(NULL);", "42883")]
    [InlineData("RETURN (NULL::geometry IS NULL)::int;", "42704")]
    public async Task A_function_that_misses_a_name_gives_no_statement_to_run(string body, string state)
    {
        await Surveys.SqlAsync(
            $"CREATE TABLE p (id int); CREATE FUNCTION f() RETURNS int {Function} {body} END $$; CREATE VIEW a AS SELECT {Point} WHERE f() = 0;"
        );

        var survey = await Surveys.RunAsync();

        Assert.Equal(["a geom: Other"], Surveys.Lines(survey));
        var text = survey.Tables[0].Problem!.Text;
        Assert.All(["select", "psql", "grant", "hunter2"], word =>
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase)
        );
        Assert.Equal(
            $"A function or foreign table behind it failed (error {state}): a name was not found. Mapvolt reads with the "
                + "search path pg_catalog, so a name in a function needs its schema. If it has one, the object is "
                + "missing. The PostgreSQL log names it.",
            text
        );
    }
}
