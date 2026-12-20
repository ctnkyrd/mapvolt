using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A condition of a style that the source cannot turn into SQL says that the table has changed, but it names a stale
/// layer only when an inspection of that layer would now give other facts: a column of the facts is gone or has another
/// type. Otherwise the host would inspect the layer again for every map and find the same facts each time.
/// </summary>
public sealed class StyleConditionRefusalTests : IAsyncLifetime
{
    private const string Table = "reader_tests.styled_rows";
    private const string KindType = "reader_tests.styled_kind";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LayerDefinition Styled => Layers.Layer(Table) with { Name = "styled" };

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP TABLE IF EXISTS {Table}; DROP TYPE IF EXISTS {KindType};");
        }
    }

    /// <summary>Two rows, with kind 'a' and 'b' in a column of the type given.</summary>
    private static Task CreateAsync(string kind) =>
        ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Table};
            DROP TYPE IF EXISTS {KindType};
            CREATE TYPE {KindType} AS ENUM ('a', 'b');
            CREATE TABLE {Table} (id int PRIMARY KEY, kind {kind}, code uuid, address inet, geom geometry(Point, 4326));
            INSERT INTO {Table} VALUES
              (1, 'a', 'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11', '10.0.0.1', 'SRID=4326;POINT(29 41)'),
              (2, 'b', 'b0eebc99-9c0b-4ef8-bb6d-6bb9bd380a12', '10.0.0.2', 'SRID=4326;POINT(32.85 39.93)');
            """
        );

    /// <summary>A map of the layer whose only rule draws the rows that fit the condition.</summary>
    private static LayerQuery Map(LayerDefinition layer, LayerFacts facts, RowFilter condition) =>
        Layers.Query(layer, facts, Layers.Everything, conditions: [condition], style: Layers.Style(Layers.Rule(0)));

    /// <summary>The read ends with an error before any chunk, with the text of a table that has changed.</summary>
    private static async Task<MapvoltException> RefusedAsync(IVectorSource source, LayerQuery query)
    {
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
        Assert.Equal(
            $"Source city, layer {query.Layer.Definition.Name}: the table has changed since the configuration was "
                + "loaded. Ask the operator to check it.",
            error.Message
        );
        Assert.NotNull(error.InnerException);
        Assert.StartsWith("A condition is not valid: ", Innermost(error).Message, StringComparison.Ordinal);
        return error;
    }

    private static Exception Innermost(Exception error)
    {
        while (error.InnerException is { } inner)
        {
            error = inner;
        }

        return error;
    }

    [Theory]
    [InlineData("kind", CompareOperator.Greater, "a")]
    [InlineData("code", CompareOperator.GreaterOrEqual, "a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11")]
    [InlineData("address", CompareOperator.Equal, "10.0.0.1")]
    [InlineData("code", CompareOperator.Equal, "not-a-uuid")]
    public async Task A_style_condition_that_the_source_cannot_build_names_no_stale_layer(
        string column,
        CompareOperator compare,
        string value
    )
    {
        await CreateAsync(KindType);
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(Styled, Ct);
        var query = Map(Styled, facts, new Compare(column, compare, value));

        var first = await RefusedAsync(source, query);
        Assert.Null(first.StaleLayer);
        var second = await RefusedAsync(source, query);
        Assert.Null(second.StaleLayer);
        Assert.Equal(Innermost(first).Message, Innermost(second).Message);

        var plain = Layers.Layer(Table) with { Name = "plain" };
        var answer = await Layers.ReadAsync(
            source,
            [Layers.Query(plain, await source.InspectAsync(plain, Ct))],
            ct: Ct
        );
        Assert.Equal([1L, 2L], answer.Ids());
    }

    /// <summary>An enum gives a column of text, as text did, so an inspection would find the same facts.</summary>
    [Fact]
    public async Task A_column_that_became_an_enum_keeps_its_facts_so_a_condition_it_cannot_order_names_no_stale_layer()
    {
        var condition = new Compare("kind", CompareOperator.Greater, "a");
        var errors = await RefusedAfterAsync(
            condition,
            $"ALTER TABLE {Table} ALTER COLUMN kind TYPE {KindType} USING kind::{KindType}",
            [2L]
        );
        Assert.All(errors, error => Assert.Null(error.StaleLayer));
    }

    /// <summary>A column of text that became int4 has another type in the facts, so the layer is stale.</summary>
    [Fact]
    public async Task A_column_that_became_int4_has_other_facts_so_a_condition_it_cannot_take_names_the_stale_layer()
    {
        var condition = new Compare("kind", CompareOperator.Equal, "x");
        var errors = await RefusedAfterAsync(
            condition,
            $"ALTER TABLE {Table} ALTER COLUMN kind TYPE int4 USING length(kind)",
            []
        );
        Assert.All(errors, error => Assert.Equal("styled", error.StaleLayer));
    }

    /// <summary>
    /// The layer is inspected on text and reads the rows that fit the condition. Then the column changes, and two
    /// sources read it with the old facts: one that learned the table from an inspection whose facts are dropped, as
    /// the host does when another layer on the table is inspected, and one that never saw the table.
    /// </summary>
    private static async Task<MapvoltException[]> RefusedAfterAsync(RowFilter condition, string change, long[] rows)
    {
        await CreateAsync("text");
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var old = await source.InspectAsync(Styled, Ct);
        Assert.Equal(rows, (await Layers.ReadAsync(source, [Map(Styled, old, condition)], ct: Ct)).Ids());

        await ReaderDatabase.RunAsync(change);
        var now = await source.InspectAsync(Styled, Ct);
        Assert.Equal(
            old.Columns.Select(c => c.Name),
            now.Columns.Select(c => c.Name) // the same columns; only the type of kind may differ
        );
        await using var fresh = ReaderDatabase.Sources();
        return
        [
            await RefusedAsync(source, Map(Styled, old, condition)),
            await RefusedAsync(fresh.Get("city"), Map(Styled, old, condition)),
        ];
    }
}
