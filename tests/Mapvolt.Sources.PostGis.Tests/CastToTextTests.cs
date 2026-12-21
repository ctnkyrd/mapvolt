using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The owner of a type may create a cast from it to text, and a cast to text would then run his function. A column of a
/// type outside pg_catalog is made text by the output function of its type instead, which runs no cast. Here an enum,
/// a composite and a range each have a cast to text that raises an error.
/// </summary>
public sealed class CastToTextTests : IAsyncLifetime
{
    private const string Schema = "pinned_casts";
    private const string Things = $"{Schema}.things";
    private const string Keyed = $"{Schema}.keyed";
    private const string Loose = $"{Schema}.loose";
    private const string FeltKeyed = $"{Schema}.felt_keyed";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Setup = $"""
        DROP SCHEMA IF EXISTS {Schema} CASCADE;
        CREATE SCHEMA {Schema};
        CREATE TYPE {Schema}.mood AS ENUM ('calm', 'wild');
        CREATE TYPE {Schema}.pair AS (a int4, b text);
        CREATE TYPE {Schema}.span AS RANGE (subtype = int4);
        CREATE FUNCTION {Schema}.no_mood({Schema}.mood) RETURNS text LANGUAGE plpgsql
          AS $$ BEGIN RAISE EXCEPTION 'planted cast ran'; END $$;
        CREATE FUNCTION {Schema}.no_pair({Schema}.pair) RETURNS text LANGUAGE plpgsql
          AS $$ BEGIN RAISE EXCEPTION 'planted cast ran'; END $$;
        CREATE FUNCTION {Schema}.no_span({Schema}.span) RETURNS text LANGUAGE plpgsql
          AS $$ BEGIN RAISE EXCEPTION 'planted cast ran'; END $$;
        CREATE CAST ({Schema}.mood AS pg_catalog.text) WITH FUNCTION {Schema}.no_mood({Schema}.mood);
        CREATE CAST ({Schema}.pair AS pg_catalog.text) WITH FUNCTION {Schema}.no_pair({Schema}.pair);
        CREATE CAST ({Schema}.span AS pg_catalog.text) WITH FUNCTION {Schema}.no_span({Schema}.span);
        CREATE TABLE {Things} (id int PRIMARY KEY, mood {Schema}.mood, pair {Schema}.pair, span {Schema}.span,
          geom geometry(Point, 4326));
        INSERT INTO {Things} VALUES
          (1, 'calm', ROW(1, 'x'), '[1,5)', 'SRID=4326;POINT(29 41)'),
          (2, 'wild', ROW(2, 'a b'), '(1,5]', 'SRID=4326;POINT(30 42)'),
          (3, NULL, NULL, NULL, 'SRID=4326;POINT(30 41)');
        CREATE TABLE {Keyed} (code {Schema}.mood PRIMARY KEY, geom geometry(Point, 4326));
        INSERT INTO {Keyed} VALUES ('wild', 'SRID=4326;POINT(30 42)'), ('calm', 'SRID=4326;POINT(29 41)');
        CREATE DOMAIN {Schema}.felt AS {Schema}.mood;
        CREATE TABLE {Loose} (id int PRIMARY KEY, mood {Schema}.mood, felt {Schema}.felt, geom geometry(Point, 4326));
        INSERT INTO {Loose} VALUES
          (1, 'calm', 'calm', 'SRID=4326;POINT(29 41)'),
          (2, 'wild', 'wild', 'SRID=4326;POINT(30 42)'),
          (3, NULL, NULL, 'SRID=4326;POINT(30 41)');
        CREATE TABLE {FeltKeyed} (code {Schema}.felt PRIMARY KEY, geom geometry(Point, 4326));
        INSERT INTO {FeltKeyed} VALUES ('wild', 'SRID=4326;POINT(30 42)'), ('calm', 'SRID=4326;POINT(29 41)');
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

    /// <summary>Without this the tests below would prove nothing: a cast to text runs the planted function.</summary>
    [Theory]
    [InlineData("mood")]
    [InlineData("pair")]
    [InlineData("span")]
    public async Task A_cast_to_text_runs_the_planted_function(string column)
    {
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            ReaderDatabase.ListAsync<string>($"SELECT {column}::text FROM {Things}")
        );

        Assert.Equal("planted cast ran", error.MessageText);
    }

    /// <summary>The texts of PostgreSQL's output functions. NULL stays NULL and does not become an empty text.</summary>
    [Fact]
    public async Task A_page_gives_each_value_as_its_type_writes_it()
    {
        var page = await Features.ReadAsync(Layer(Things), ["mood", "pair", "span"]);

        Assert.Equal(
            [
                ["1", "calm", "(1,x)", "[1,5)"],
                ["2", "wild", "(2,\"a b\")", "(1,5]"],
                ["3", null, null, null],
            ],
            page.Rows.Select(row => row.Values)
        );
    }

    [Fact]
    public async Task A_count_with_a_condition_on_an_enum_counts_its_rows()
    {
        var count = await Features.CountAsync(
            Layer(Things),
            filter: new Compare("mood", CompareOperator.Equal, "calm")
        );

        Assert.Equal("1", count);
    }

    public static TheoryData<RowFilter, string[]> Conditions =>
        new()
        {
            { new Compare("mood", CompareOperator.Equal, "wild"), ["2"] },
            { new Compare("mood", CompareOperator.NotEqual, "wild"), ["1"] },
            { new AnyOf("mood", ["calm", "wild"]), ["1", "2"] },
            { new Like("mood", "c%", true), ["1"] },
            { new Like("mood", "W%", false), ["2"] },
            // NULL is not 'calm' and not anything else: the row without a mood is never found.
            { new Not(new Compare("mood", CompareOperator.Equal, "calm")), ["2"] },
            { new Not(new Like("mood", "%", true)), [] },
        };

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task A_condition_on_an_enum_finds_its_rows(RowFilter filter, string[] ids)
    {
        var page = await Features.ReadAsync(Layer(Things), ["mood"], filter: filter);

        Assert.Equal(ids, page.Column(0));
    }

    [Fact]
    public async Task A_map_with_an_enum_key_reads_every_row_with_a_key_of_its_own()
    {
        var map = await Layers.ReadAsync(Layer(Keyed));

        Assert.Equal((2, 0), (map.Rows, map.Skipped));
        Assert.Equal(2, map.Shapes.Select(shape => shape.Key).Distinct().Count());
    }

    [Fact]
    public async Task A_page_with_an_enum_key_gives_the_key_as_the_enum_writes_it()
    {
        var page = await Features.ReadAsync(Layer(Keyed), []);

        Assert.Equal(["calm", "wild"], page.Column(0));
    }

    [Fact]
    public async Task A_rule_on_an_enum_draws_its_rows()
    {
        var calm = new Compare("mood", CompareOperator.Equal, "calm");

        var map = await Layers.ReadAsync(
            Layer(Things),
            box: Layers.Everything,
            conditions: [calm],
            style: Layers.Style(Layers.Rule(0))
        );

        Assert.Equal([1L], map.Ids());
    }

    /// <summary>
    /// The key of a map, as the statement writes it, for an enum and for a domain over it, read under the search path of
    /// the server. The key of a layer has no NULL, so the statement runs here on its own, to show that a NULL stays NULL.
    /// A cast to text would run the planted function, so the labels show that none ran.
    /// </summary>
    [Theory]
    [InlineData("mood")]
    [InlineData("felt")]
    public async Task A_map_key_of_an_enum_or_a_domain_over_it_is_its_label_and_runs_no_cast(string column)
    {
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            ReaderDatabase.ListAsync<string>($"SELECT {column}::text FROM {Loose}")
        );
        Assert.Equal("planted cast ran", error.MessageText); // else the answer below would prove nothing
        var layer = Layer(Loose);
        Tables.TableInfo table;
        await using (var normal = await RawConnection.OpenAsync(null))
        {
            table = await new Tables.Catalog(normal, Ct).FindTableAsync(layer);
        }

        var facts = new LayerFacts(
            new Projection.ClosedFormProjection().Resolve("EPSG:4326"),
            null,
            [column],
            true,
            3,
            null,
            null,
            [],
            []
        );
        var built = Queries.MapQuery.Build(
            Layers.Query(layer, facts, new Box(28, 40, 31, 43)),
            table,
            GeometryEncoding.Twkb
        )!;
        await using var pinned = await RawConnection.OpenAsync("pg_catalog, pg_temp");
        await using var command = new Npgsql.NpgsqlCommand(built.Sql + " ORDER BY 3", pinned);
        foreach (var value in built.Values)
        {
            command.Parameters.Add(value.Clone());
        }

        var keys = new List<string?>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                keys.Add(reader.IsDBNull(2) ? null : reader.GetString(2));
            }
        }

        Assert.Equal(["calm", "wild", null], keys);

        // Through the source, with the column as the key of the layer: a statement that PostgreSQL cannot plan would be
        // refused, and the layer marked as changed, on every read.
        var keyed = Layers.Layer(column == "felt" ? FeltKeyed : Keyed, extent: new Box(28, 40, 31, 43));
        Layers.Answer? map = null;
        var refused = await Record.ExceptionAsync(async () => map = await Layers.ReadAsync(keyed));
        Assert.Null((refused as MapvoltException)?.StaleLayer);
        Assert.Null(refused);
        Assert.Equal((2, 0), (map!.Rows, map.Skipped));
        Assert.Equal(2, map.Shapes.Select(shape => shape.Key).Distinct().Count());
    }

    /// <summary>
    /// The catalog marks a column whose final base type is an enum, also through a domain, and the domain itself. The
    /// map key needs both marks: the output function of enums does not take a domain.
    /// </summary>
    [Fact]
    public async Task The_catalog_marks_an_enum_column_and_a_domain_over_an_enum()
    {
        await using var normal = await RawConnection.OpenAsync(null);

        var table = await new Tables.Catalog(normal, Ct).FindTableAsync(Layer(Loose));

        Assert.Equal(
            [("id", false, false), ("mood", true, false), ("felt", true, true), ("geom", false, false)],
            table.Columns.Select(c => (c.Name, c.IsEnum, c.IsDomain))
        );
    }

    /// <summary>The key of an enum goes through the output function of enums, which needs no guard for NULL.</summary>
    [Fact]
    public async Task A_map_key_of_an_enum_is_written_by_the_output_function_of_enums()
    {
        var layer = Layers.Layer(Keyed, extent: new Box(28, 40, 31, 43));
        await using var sources = ReaderDatabase.Sources();
        var facts = await sources.Get("city").InspectAsync(layer, Ct);
        Tables.TableInfo table;
        await using (var normal = await RawConnection.OpenAsync(null))
        {
            table = await new Tables.Catalog(normal, Ct).FindTableAsync(layer);
        }

        var built = Queries.MapQuery.Build(
            Layers.Query(layer, facts, new Box(28, 40, 31, 43)),
            table,
            GeometryEncoding.Twkb
        )!;

        Assert.Contains("pg_catalog.textin(pg_catalog.enum_out(\"code\"))", built.Sql, StringComparison.Ordinal);
    }
}
