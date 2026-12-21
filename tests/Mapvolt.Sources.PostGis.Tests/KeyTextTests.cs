using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Keys whose type is not PostgreSQL's own. The text of an enum key comes from the output function of enums, every other
/// one from format, never from a cast. Labels with odd characters, an array of an enum, a domain over a domain over an
/// enum, an enum in a composite key, a composite and a range, an enum made after the source started, and a domain over
/// text. Each of these types carries a cast to text that raises, so a cast that ran would show.
/// </summary>
public sealed class KeyTextTests : IAsyncLifetime
{
    private const string Schema = "key_text";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Setup = $"""
        DROP SCHEMA IF EXISTS {Schema} CASCADE;
        CREATE SCHEMA {Schema};
        CREATE TYPE {Schema}.mood AS ENUM ('a''b', 'İı', 'x,y', '[z]', ' ', 'back\slash');
        CREATE FUNCTION {Schema}.no_mood({Schema}.mood) RETURNS text LANGUAGE plpgsql
          AS $$ BEGIN RAISE EXCEPTION 'planted cast ran'; END $$;
        CREATE CAST ({Schema}.mood AS pg_catalog.text) WITH FUNCTION {Schema}.no_mood({Schema}.mood) AS IMPLICIT;
        CREATE DOMAIN {Schema}.felt AS {Schema}.mood;
        CREATE DOMAIN {Schema}.felt2 AS {Schema}.felt;
        CREATE TYPE {Schema}.pair AS (a int4, b text);
        CREATE TYPE {Schema}.span AS RANGE (subtype = int4);
        CREATE FUNCTION {Schema}.no_pair({Schema}.pair) RETURNS text LANGUAGE plpgsql
          AS $$ BEGIN RAISE EXCEPTION 'planted cast ran'; END $$;
        CREATE CAST ({Schema}.pair AS pg_catalog.text) WITH FUNCTION {Schema}.no_pair({Schema}.pair) AS IMPLICIT;
        CREATE FUNCTION {Schema}.no_span({Schema}.span) RETURNS text LANGUAGE plpgsql
          AS $$ BEGIN RAISE EXCEPTION 'planted cast ran'; END $$;
        CREATE CAST ({Schema}.span AS pg_catalog.text) WITH FUNCTION {Schema}.no_span({Schema}.span) AS IMPLICIT;
        CREATE TABLE {Schema}.labels (code {Schema}.mood PRIMARY KEY, geom public.geometry(Point, 4326));
        INSERT INTO {Schema}.labels SELECT m, public.ST_SetSRID(public.ST_MakePoint(29 + i * 0.1, 41), 4326)
          FROM pg_catalog.unnest(pg_catalog.enum_range(NULL::{Schema}.mood)) WITH ORDINALITY AS u(m, i);
        CREATE TABLE {Schema}.arrays (codes {Schema}.mood[] PRIMARY KEY, geom public.geometry(Point, 4326));
        INSERT INTO {Schema}.arrays VALUES (ARRAY['a''b', 'x,y']::{Schema}.mood[], 'SRID=4326;POINT(29 41)'),
          (ARRAY[' ']::{Schema}.mood[], 'SRID=4326;POINT(30 42)');
        CREATE TABLE {Schema}.deep (code {Schema}.felt2 PRIMARY KEY, geom public.geometry(Point, 4326));
        INSERT INTO {Schema}.deep VALUES ('x,y', 'SRID=4326;POINT(29 41)'), ('İı', 'SRID=4326;POINT(30 42)');
        CREATE TABLE {Schema}.combo (code {Schema}.mood, n int, geom public.geometry(Point, 4326), PRIMARY KEY (code, n));
        INSERT INTO {Schema}.combo VALUES ('x,y', 1, 'SRID=4326;POINT(29 41)'), ('x,y', 2, 'SRID=4326;POINT(30 42)'),
          (' ', 1, 'SRID=4326;POINT(30 41)');
        CREATE TABLE {Schema}.by_pair (code {Schema}.pair PRIMARY KEY, geom public.geometry(Point, 4326));
        INSERT INTO {Schema}.by_pair VALUES (ROW(1, 'x'), 'SRID=4326;POINT(29 41)'), (ROW(1, 'y z'), 'SRID=4326;POINT(30 42)');
        CREATE TABLE {Schema}.by_span (code {Schema}.span PRIMARY KEY, geom public.geometry(Point, 4326));
        INSERT INTO {Schema}.by_span VALUES ('[1,3)', 'SRID=4326;POINT(29 41)'), ('[2,9)', 'SRID=4326;POINT(30 42)');
        CREATE DOMAIN {Schema}.label AS pg_catalog.text;
        CREATE FUNCTION {Schema}.no_label({Schema}.label) RETURNS text LANGUAGE plpgsql
          AS $$ BEGIN RAISE EXCEPTION 'planted cast ran'; END $$;
        CREATE CAST ({Schema}.label AS pg_catalog.text) WITH FUNCTION {Schema}.no_label({Schema}.label) AS IMPLICIT;
        CREATE TABLE {Schema}.labelled (code {Schema}.label PRIMARY KEY, geom public.geometry(Point, 4326));
        INSERT INTO {Schema}.labelled VALUES ('one', 'SRID=4326;POINT(29 41)'), ('two', 'SRID=4326;POINT(30 42)');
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
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        }
    }

    private static LayerDefinition Layer(string table) => Layers.Layer(table, extent: new Box(28, 40, 31, 43));

    /// <summary>Every label is a key of its own, also those with a quote, a comma, brackets, a space and Turkish letters.</summary>
    [Fact]
    public async Task A_map_with_enum_labels_of_odd_characters_gives_each_row_a_key_of_its_own()
    {
        var map = await Layers.ReadAsync(Layer($"{Schema}.labels"), box: Layers.Everything);

        Assert.Equal((6, 0), (map.Rows, map.Skipped));
        Assert.Equal(6, map.Shapes.Select(shape => shape.Key).Distinct().Count());
    }

    [Fact]
    public async Task A_page_with_enum_labels_of_odd_characters_gives_each_label_as_written()
    {
        var page = await Features.ReadAsync(Layer($"{Schema}.labels"), []);

        Assert.Equal(["a'b", "İı", "x,y", "[z]", " ", "back\\slash"], page.Column(0));
    }

    /// <summary>
    /// Keys made of an enum but not an enum themselves, and keys of a composite or a range: none may be refused, and none
    /// may mark the layer as changed.
    /// </summary>
    [Theory]
    [InlineData("arrays", 2)]
    [InlineData("deep", 2)]
    [InlineData("combo", 3)]
    [InlineData("by_pair", 2)]
    [InlineData("by_span", 2)]
    public async Task A_map_with_a_key_of_a_type_outside_pg_catalog_reads_every_row_and_runs_no_cast(
        string table,
        int rows
    )
    {
        Layers.Answer? map = null;
        var refused = await Record.ExceptionAsync(async () =>
            map = await Layers.ReadAsync(Layer($"{Schema}.{table}"), box: Layers.Everything)
        );

        Assert.Null((refused as MapvoltException)?.StaleLayer);
        Assert.Null(refused);
        Assert.Equal((rows, 0), (map!.Rows, map.Skipped));
        Assert.Equal(rows, map.Shapes.Select(shape => shape.Key).Distinct().Count());
    }

    /// <summary>array_out quotes only what needs it, and arrays of an enum follow the order of its labels.</summary>
    [Theory]
    [InlineData("arrays", new[] { "{a'b,\"x,y\"}", "{\" \"}" })]
    [InlineData("deep", new[] { "İı", "x,y" })]
    [InlineData("by_pair", new[] { "(1,x)", "(1,\"y z\")" })]
    [InlineData("by_span", new[] { "[1,3)", "[2,9)" })]
    public async Task A_page_with_a_key_of_a_type_outside_pg_catalog_gives_its_text(string table, string[] keys)
    {
        var page = await Features.ReadAsync(Layer($"{Schema}.{table}"), []);

        Assert.Equal(keys, page.Column(0));
    }

    /// <summary>PostgreSQL ignores a cast from a domain, so a domain over text is cast as text itself.</summary>
    [Fact]
    public async Task A_domain_over_text_with_a_planted_cast_is_read_and_compared_without_it()
    {
        var layer = Layer($"{Schema}.labelled");

        var map = await Layers.ReadAsync(layer, box: Layers.Everything);
        var page = await Features.ReadAsync(layer, [], filter: new Like("code", "o%", true));

        Assert.Equal(2, map.Shapes.Select(shape => shape.Key).Distinct().Count());
        Assert.Equal(["one"], page.Column(0));
    }

    /// <summary>The statement names the output function of enums, so an enum younger than the pool works at once.</summary>
    [Fact]
    public async Task An_enum_made_after_the_source_started_is_a_map_key_at_once()
    {
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var first = Layer($"{Schema}.labels");
        var facts = await source.InspectAsync(first, Ct);
        await Layers.ReadAsync(source, [Layers.Query(first, facts, Layers.Everything)], ct: Ct);

        await ReaderDatabase.RunAsync(
            $"""
            CREATE TYPE {Schema}.late AS ENUM ('new', 'newer');
            CREATE TABLE {Schema}.late_keyed (code {Schema}.late PRIMARY KEY, geom public.geometry(Point, 4326));
            INSERT INTO {Schema}.late_keyed VALUES ('newer', 'SRID=4326;POINT(29 41)'), ('new', 'SRID=4326;POINT(30 42)');
            """
        );
        var late = Layer($"{Schema}.late_keyed");
        var lateFacts = await source.InspectAsync(late, Ct);
        var map = await Layers.ReadAsync(source, [Layers.Query(late, lateFacts, Layers.Everything)], ct: Ct);
        var page = await Features.ReadAsync(source, Features.Page(late, lateFacts, []));

        Assert.Equal(2, map.Shapes.Select(shape => shape.Key).Distinct().Count());
        Assert.Equal(["new", "newer"], page.Column(0));
    }
}
