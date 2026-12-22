using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A read that PostgreSQL refuses because a table, column, function or operator named in our own statement does not
/// exist any more (SQLSTATE 42P01, 42703 or 42883 at a position in the statement) names its layer as stale, so that the
/// host inspects it again. Each case reads with the facts of an inspection made before the table changed, on the same
/// source. An error raised inside a function is not stale: no inspection can repair it.
/// </summary>
public sealed class ReadRefusedTests : IAsyncLifetime
{
    internal const string Table = "reader_tests.refused_rows";
    internal const string KindType = "reader_tests.refused_kind";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static readonly RowFilter KindIsA = new Compare("kind", CompareOperator.Equal, "a");
    private static readonly RowFilter _kindAfterA = new Compare("kind", CompareOperator.Greater, "a");

    /// <summary>The extent is given, so that the facts do not depend on statistics of a table that was rewritten.</summary>
    private static LayerDefinition Rows(string name = "refused", string table = Table) =>
        Layers.Layer(table, extent: new Box(28, 40, 31, 43)) with
        {
            Name = name,
        };

    internal static LayerDefinition Styled(RowFilter condition, string name = "refused", string table = Table) =>
        Rows(name, table) with
        {
            StyleConditions = [new StyleCondition("default", 0, condition)],
        };

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync(
                $"""
                DROP VIEW IF EXISTS reader_tests.refused_view;
                DROP TABLE IF EXISTS {Table}, reader_tests.refused_base, reader_tests.refused_names;
                DROP FUNCTION IF EXISTS reader_tests.refused_label(int);
                DROP TYPE IF EXISTS {KindType};
                """
            );
        }
    }

    /// <summary>Two rows: kind 'a' and 'b'. <c>note</c> is the last column.</summary>
    internal static Task CreateAsync(string table = Table) =>
        ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {table};
            DROP TYPE IF EXISTS {KindType};
            CREATE TYPE {KindType} AS ENUM ('a', 'b');
            CREATE TABLE {table} (id int PRIMARY KEY, geom geometry(Point, 4326), kind text, note text)
              WITH (autovacuum_enabled = false);
            INSERT INTO {table} VALUES (1, 'SRID=4326;POINT(29 41)', 'a', 'n1'), (2, 'SRID=4326;POINT(30 42)', 'b', 'n2');
            ANALYZE {table};
            """
        );

    internal static Task ToEnumAsync(string table = Table) =>
        ReaderDatabase.RunAsync($"ALTER TABLE {table} ALTER COLUMN kind TYPE {KindType} USING kind::{KindType}");

    internal static string Changed(string layer) =>
        $"Source city, layer {layer}: the table has changed since the configuration was loaded. "
        + "Ask the operator to check it.";

    /// <summary>The text of a 42883 that came again after an inspection found the table unchanged.</summary>
    internal static string Missing(string layer) =>
        $"Source city, layer {layer}: the database says that a function or operator for this layer is missing or not "
        + "visible to this server. The table has not changed. Trying again does not help until the operator has fixed "
        + "it. Ask the operator to check the log.";

    /// <summary>A map of the layer whose only rule draws the rows that fit the condition.</summary>
    internal static LayerQuery Map(LayerDefinition layer, LayerFacts facts, RowFilter condition) =>
        Layers.Query(layer, facts, Layers.Everything, conditions: [condition], style: Layers.Style(Layers.Rule(0)));

    private static LayerQuery Plain(LayerDefinition layer, LayerFacts facts) =>
        Layers.Query(layer, facts, Layers.Everything);

    private static LayerQuery Page(LayerDefinition layer, LayerFacts facts) =>
        Features.Page(layer, facts, [.. facts.Columns.Select(c => c.Name).Except(facts.Key)]);

    /// <summary>
    /// The read ends with the text of a table that has changed, the error of PostgreSQL inside, at a position in the
    /// statement, and names the layer as stale. No chunk comes when the layer is the only query.
    /// </summary>
    private static async Task<MapvoltException> StaleAsync(IVectorSource source, LayerQuery query, string sqlState)
    {
        var layer = query.Layer.Definition.Name;
        var chunks = 0;
        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
        {
            using var lease = new TestLease();
            await foreach (var chunk in source.ReadAsync([query], lease, Ct))
            {
                chunk.Dispose();
                chunks++;
            }
        });
        Assert.Equal(0, chunks);
        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(Changed(layer), error.Message);
        var postgres = Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(sqlState, postgres.SqlState);
        Assert.True(postgres.Position > 0, $"position {postgres.Position}");
        Assert.Equal(layer, error.StaleLayer);
        return error;
    }

    private static async Task<MapvoltException> InspectionRefusesAsync(IVectorSource source, LayerDefinition layer)
    {
        var error = await Assert.ThrowsAsync<MapvoltException>(async () => await source.InspectAsync(layer, Ct));
        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Null(error.StaleLayer);
        return error;
    }

    /// <summary>What a map and Capabilities can tell of a layer, compared as the host compares facts.</summary>
    private static void AssertSameFacts(LayerFacts expected, LayerFacts actual)
    {
        Assert.Equal(expected.Key, actual.Key);
        Assert.Equal(expected.Columns, actual.Columns);
        static LayerFacts Plain(LayerFacts facts) =>
            facts with
            {
                Key = default,
                Columns = default,
                Warnings = default,
                EstimatedRows = 0,
                PolygonsOverlap = null,
            };
        Assert.Equal(Plain(expected), Plain(actual));
    }

    [Fact]
    public async Task A_dropped_table_is_stale_for_maps_pages_and_counts_and_its_inspection_fails()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows();
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, (await Layers.ReadAsync(source, [Plain(layer, facts)], ct: Ct)).Rows);

        await ReaderDatabase.RunAsync($"DROP TABLE {Table}");

        await StaleAsync(source, Plain(layer, facts), "42P01");
        await StaleAsync(source, Page(layer, facts), "42P01");
        await StaleAsync(source, Features.Count(layer, facts), "42P01");
        await InspectionRefusesAsync(source, layer);
    }

    [Fact]
    public async Task A_dropped_column_that_only_a_style_condition_uses_is_stale_and_its_inspection_fails()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Styled(KindIsA);
        var facts = await source.InspectAsync(layer, Ct);

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} DROP COLUMN kind");

        await StaleAsync(source, Map(layer, facts, KindIsA), "42703");
        Assert.Equal(2, (await Layers.ReadAsync(source, [Plain(layer, facts)], ct: Ct)).Rows);
        var error = await InspectionRefusesAsync(source, layer);
        Assert.Equal(
            "Layer refused, style default, rule 1: A condition is not valid: table reader_tests.refused_rows has no "
                + "column kind. Check the spelling; capital letters count.",
            error.Message
        );
    }

    [Fact]
    public async Task A_renamed_filter_column_is_stale_and_its_inspection_fails()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows() with { Filter = KindIsA };
        var facts = await source.InspectAsync(layer, Ct);

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} RENAME COLUMN kind TO sort");

        await StaleAsync(source, Plain(layer, facts), "42703");
        var error = await InspectionRefusesAsync(source, layer);
        Assert.Equal(
            "Layer refused, filter: A condition is not valid: table reader_tests.refused_rows has no column kind. "
                + "Check the spelling; capital letters count.",
            error.Message
        );
    }

    [Fact]
    public async Task A_dropped_column_that_only_the_facts_carry_is_stale_for_pages_and_the_inspection_drops_it()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows();
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Contains(facts.Columns, c => c.Name == "note");

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} DROP COLUMN note");

        await StaleAsync(source, Page(layer, facts), "42703");
        Assert.Equal(2, (await Layers.ReadAsync(source, [Plain(layer, facts)], ct: Ct)).Rows);
        var now = await source.InspectAsync(layer, Ct);
        Assert.DoesNotContain(now.Columns, c => c.Name == "note");
    }

    [Fact]
    public async Task A_column_that_became_an_enum_under_an_order_is_stale_and_its_inspection_refuses_the_order()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Styled(_kindAfterA);
        var facts = await source.InspectAsync(layer, Ct);

        await ToEnumAsync();

        await StaleAsync(source, Map(layer, facts, _kindAfterA), "42883");
        var error = await InspectionRefusesAsync(source, layer);
        Assert.Equal(
            "Layer refused, style default, rule 1: A condition is not valid: column kind (refused_kind) has no order, "
                + "so it can only be equal or not equal, or one of a list.",
            error.Message
        );
    }

    /// <summary>The facts stay the same, but the inspection learns the new type, and the next map is built for it.</summary>
    [Fact]
    public async Task A_column_that_became_an_enum_under_equal_is_stale_once_and_then_reads_with_the_same_facts()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Styled(KindIsA);
        var facts = await source.InspectAsync(layer, Ct);

        await ToEnumAsync();

        await StaleAsync(source, Map(layer, facts, KindIsA), "42883");
        AssertSameFacts(facts, await source.InspectAsync(layer, Ct));
        var answer = await Layers.ReadAsync(source, [Map(layer, facts, KindIsA)], ct: Ct);
        Assert.Equal([1L], answer.Ids());
    }

    [Fact]
    public async Task A_filter_column_that_became_int4_is_stale_and_the_inspection_gives_its_new_type()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows() with { Filter = new Compare("kind", CompareOperator.Equal, "1") };
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Equal(AttributeType.Text, facts.Columns.Single(c => c.Name == "kind").Type);

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} ALTER COLUMN kind TYPE int4 USING 1");

        await StaleAsync(source, Plain(layer, facts), "42883");
        var now = await source.InspectAsync(layer, Ct);
        Assert.Equal(AttributeType.Int32, now.Columns.Single(c => c.Name == "kind").Type);
    }

    /// <summary>The old description fits again: the next page works without an inspection in between.</summary>
    [Fact]
    public async Task A_column_dropped_and_added_back_is_stale_only_while_it_is_missing()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows();
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, (await Features.ReadAsync(source, Page(layer, facts))).Rows.Count);

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} DROP COLUMN note");
        await StaleAsync(source, Page(layer, facts), "42703");

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} ADD COLUMN note text");
        var page = await Features.ReadAsync(source, Page(layer, facts));
        Assert.Equal(2, page.Rows.Count);
        var note = Array.IndexOf([.. Page(layer, facts).Columns], "note");
        Assert.Equal([null, null], page.Column(note));
        AssertSameFacts(facts, await source.InspectAsync(layer, Ct));
    }

    /// <summary>
    /// Only a missing function or operator can stay after an inspection that found the table unchanged. A column that is
    /// dropped again after such an inspection is stale again.
    /// </summary>
    [Fact]
    public async Task A_column_dropped_again_after_an_inspection_found_it_back_is_stale_again()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows();
        var facts = await source.InspectAsync(layer, Ct);

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} DROP COLUMN note");
        await StaleAsync(source, Page(layer, facts), "42703");
        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} ADD COLUMN note text");
        AssertSameFacts(facts, await source.InspectAsync(layer, Ct));
        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} DROP COLUMN note");

        await StaleAsync(source, Page(layer, facts), "42703");
    }

    /// <summary>
    /// The column becomes an enum and text again before the inspection, which then finds the table as the source knew
    /// it. To the source this is a 42883 that an inspection did not repair, as a function of PostGIS that only maps use
    /// would be. The next ones are not stale for 60 s, so that the host does not inspect the layer again and again; they
    /// stay loud.
    /// </summary>
    /// <returns>Also the facts of a layer <c>plain</c> on the same table, inspected before any change.</returns>
    private static async Task<(
        IVectorSource Source,
        LayerQuery Query,
        LayerFacts Facts,
        LayerQuery Plain
    )> RefusedAfterAnUnchangedInspectionAsync(PostGisSources sources, bool readBetween)
    {
        await CreateAsync();
        var source = sources.Get("city");
        var layer = Styled(KindIsA);
        var facts = await source.InspectAsync(layer, Ct);
        var query = Map(layer, facts, KindIsA);
        var plain = Rows("plain");
        var plainQuery = Plain(plain, await source.InspectAsync(plain, Ct));

        await ToEnumAsync();
        await StaleAsync(source, query, "42883");
        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} ALTER COLUMN kind TYPE text USING kind::text");
        AssertSameFacts(facts, await source.InspectAsync(layer, Ct));
        if (readBetween)
        {
            var answer = await Layers.ReadAsync(source, [query], ct: Ct);
            Assert.Equal([1L], answer.Ids());
        }
        await ToEnumAsync();
        return (source, query, facts, plainQuery);
    }

    /// <summary>
    /// The refusal does not name the layer as stale. Its text says that the table has not changed and names neither the
    /// operator nor its types; the error of PostgreSQL inside, which is for the log, does.
    /// </summary>
    private static async Task LatchedAsync(IVectorSource source, LayerQuery query)
    {
        var (chunks, error) = await RefusedAsync(source, query);

        Assert.Empty(chunks);
        Assert.Equal((ErrorKind.SourceUnavailable, Missing(query.Layer.Definition.Name)), (error.Kind, error.Message));
        var postgres = Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal("42883", postgres.SqlState);
        Assert.Contains("refused_kind", postgres.MessageText, StringComparison.Ordinal);
        Assert.True(postgres.Position > 0, $"position {postgres.Position}");
        Assert.Null(error.StaleLayer);
    }

    [Fact]
    public async Task A_second_42883_after_an_inspection_found_the_table_unchanged_is_not_stale()
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, query, _, _) = await RefusedAfterAnUnchangedInspectionAsync(sources, readBetween: false);

        await LatchedAsync(source, query);
    }

    /// <summary>Only a missing function or operator is held. A dropped column is a changed table, and is told so.</summary>
    [Fact]
    public async Task A_column_dropped_while_a_42883_is_held_is_stale_with_the_text_of_a_changed_table()
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, query, _, _) = await RefusedAfterAnUnchangedInspectionAsync(sources, readBetween: false);
        await LatchedAsync(source, query);

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} DROP COLUMN kind");

        await StaleAsync(source, query, "42703");
    }

    /// <summary>A read that works proves only that its own statement works. Only the 60 s end the latch.</summary>
    [Fact]
    public async Task A_42883_after_a_read_that_worked_is_still_held_within_60_s()
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, query, _, _) = await RefusedAfterAnUnchangedInspectionAsync(sources, readBetween: true);

        await LatchedAsync(source, query);
    }

    /// <summary>A page and a count compare no kind, so they work on the enum while the map is refused.</summary>
    [Theory]
    [InlineData("page")]
    [InlineData("count")]
    public async Task A_latched_refusal_stays_latched_while_pages_and_counts_of_the_layer_work(string between)
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, query, facts, _) = await RefusedAfterAnUnchangedInspectionAsync(sources, readBetween: false);
        var layer = query.Layer.Definition;
        await LatchedAsync(source, query);

        if (between == "page")
        {
            Assert.Equal(2, (await Features.ReadAsync(source, Page(layer, facts))).Rows.Count);
        }
        else
        {
            var count = await Features.ReadAsync(source, Features.Count(layer, facts));
            Assert.Equal("2", Assert.Single(Assert.Single(count.Rows).Values));
        }

        await LatchedAsync(source, query);
    }

    /// <summary>Both layers share what the source knows of the table, and the latch of that table.</summary>
    [Fact]
    public async Task A_latched_refusal_stays_latched_while_another_layer_of_the_table_reads()
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, query, _, plain) = await RefusedAfterAnUnchangedInspectionAsync(sources, readBetween: false);
        await LatchedAsync(source, query);

        var answer = await Layers.ReadAsync(source, [plain], ct: Ct);
        Assert.Equal(2, answer.Rows);

        await LatchedAsync(source, query);
    }

    /// <summary>The chunks that came, by layer, and the error that ended the read.</summary>
    internal static async Task<(List<int> Layers, MapvoltException Error)> RefusedAsync(
        IVectorSource source,
        params LayerQuery[] queries
    )
    {
        var layers = new List<int>();
        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
        {
            using var lease = new TestLease();
            await foreach (var chunk in source.ReadAsync(queries, lease, Ct))
            {
                layers.Add(chunk.Layer);
                chunk.Dispose();
            }
        });
        return (layers, error);
    }

    // ---- an error inside a function ----

    /// <summary>
    /// A view whose label comes from a function that reads another table. When that table is dropped, PostgreSQL
    /// refuses the read inside the function body, not at a name in our statement. No inspection can repair that, so the
    /// layer is not stale and its facts stay the same.
    /// </summary>
    [Fact]
    public async Task An_error_inside_a_function_is_not_stale()
    {
        await ReaderDatabase.RunAsync(
            """
            DROP VIEW IF EXISTS reader_tests.refused_view;
            DROP TABLE IF EXISTS reader_tests.refused_base, reader_tests.refused_names;
            CREATE TABLE reader_tests.refused_names (id int PRIMARY KEY, name text);
            INSERT INTO reader_tests.refused_names VALUES (1, 'one'), (2, 'two');
            CREATE TABLE reader_tests.refused_base (id int PRIMARY KEY, geom geometry(Point, 4326));
            INSERT INTO reader_tests.refused_base VALUES (1, 'SRID=4326;POINT(29 41)'), (2, 'SRID=4326;POINT(30 42)');
            CREATE OR REPLACE FUNCTION reader_tests.refused_label(int) RETURNS text LANGUAGE plpgsql STABLE
              AS $$ BEGIN RETURN (SELECT name FROM reader_tests.refused_names WHERE id = $1); END $$;
            CREATE VIEW reader_tests.refused_view AS
              SELECT id, geom, reader_tests.refused_label(id) AS label FROM reader_tests.refused_base;
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows("labelled", "reader_tests.refused_view") with { Key = ["id"] };
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Equal(["one", "two"], (await Features.ReadAsync(source, Page(layer, facts))).Column(1));

        await ReaderDatabase.RunAsync("DROP TABLE reader_tests.refused_names");

        var (chunks, error) = await RefusedAsync(source, Page(layer, facts));
        Assert.Empty(chunks);
        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(
            "Source city, layer labelled: a function that the table or view calls failed in the database. "
                + "Ask the operator to check the log.",
            error.Message
        );
        var advice = Assert.IsAssignableFrom<System.Data.Common.DbException>(error.InnerException);
        var postgres = Assert.IsType<PostgresException>(advice.InnerException);
        Assert.Equal(("42P01", "42P01", 0), (advice.SqlState, postgres.SqlState, postgres.Position));
        Assert.Null(error.StaleLayer);
        AssertSameFacts(facts, await source.InspectAsync(layer, Ct));
    }
}
