using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The source checks the condition of every rule of every style when it inspects the layer, with the same check as for
/// <c>filter</c>. A condition it cannot turn into SQL is refused there, so a map never finds it. If a read still refuses
/// a condition, the table has changed under the facts, and the layer is named stale so that the host inspects it again.
/// </summary>
public sealed class StyleConditionRefusalTests : IAsyncLifetime
{
    internal const string Table = "reader_tests.styled_rows";
    private const string KindType = "reader_tests.styled_kind";
    private const string Uuid = "a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LayerDefinition Styled => Layers.Layer(Table) with { Name = "styled" };

    internal static LayerDefinition StyledWith(RowFilter condition) =>
        Styled with
        {
            StyleConditions = [new StyleCondition("default", 0, condition)],
        };

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP TABLE IF EXISTS {Table}; DROP TYPE IF EXISTS {KindType};");
        }
        await RightsSchema.DropAsync();
    }

    /// <summary>
    /// Two rows. Row 1 has kind 'a', a uuid, an address and a time; row 2 has kind 'b' and no address. With statistics,
    /// so that two inspections give the same facts.
    /// </summary>
    internal static Task CreateAsync(string kind = KindType) =>
        ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Table};
            DROP TYPE IF EXISTS {KindType};
            CREATE EXTENSION IF NOT EXISTS citext SCHEMA reader_tests;
            CREATE TYPE {KindType} AS ENUM ('a', 'b');
            CREATE TABLE {Table} (id int PRIMARY KEY, kind {kind}, code uuid, address inet, flag bool, r float4,
              t timestamp, name reader_tests.citext, geom geometry(Point, 4326)) WITH (autovacuum_enabled = false);
            INSERT INTO {Table} VALUES
              (1, 'a', '{Uuid}', '10.0.0.1', true, 1.5, '2024-05-31 13:30:00', 'İzmir', 'SRID=4326;POINT(29 41)'),
              (2, 'b', 'b0eebc99-9c0b-4ef8-bb6d-6bb9bd380a12', NULL, false, 2.5, '2024-06-01 08:00:00', 'Iğdır',
               'SRID=4326;POINT(32.85 39.93)');
            ANALYZE {Table};
            """
        );

    /// <summary>A condition of each kind that the source cannot build, and the reason it gives for it.</summary>
    private static readonly Dictionary<string, (RowFilter Condition, string Reason)> _cannotBuild = new()
    {
        ["an order on an enum"] = (
            new Compare("kind", CompareOperator.Greater, "a"),
            "column kind (styled_kind) has no order, so it can only be equal or not equal, or one of a list"
        ),
        ["an order on citext"] = (
            new Compare("name", CompareOperator.Less, "b"),
            "column name (citext) has no order, so it can only be equal or not equal, or one of a list"
        ),
        ["an order on a uuid"] = (
            new Compare("code", CompareOperator.GreaterOrEqual, Uuid),
            "column code (uuid) has no order, so it can only be equal or not equal, or one of a list"
        ),
        ["an order on a boolean"] = (
            new Compare("flag", CompareOperator.Less, true),
            "column flag (bool) has no order, so it can only be equal or not equal, or one of a list"
        ),
        ["equal on inet"] = (
            new Compare("address", CompareOperator.Equal, "10.0.0.1"),
            "column address has the type inet, which cannot be compared. Use a view"
        ),
        ["a list on inet"] = (
            new AnyOf("address", ["10.0.0.1"]),
            "column address has the type inet, which cannot be compared. Use a view"
        ),
        ["a uuid of the wrong form"] = (
            new Compare("code", CompareOperator.Equal, "not-a-uuid"),
            "the value not-a-uuid does not fit column code, which has the type uuid"
        ),
        ["a number too large for float4"] = (
            new Compare("r", CompareOperator.Greater, 1e39),
            "the value 1E+39 does not fit column r, which has the type float4"
        ),
        ["a zone against a timestamp"] = (
            new Compare("t", CompareOperator.Equal, "2024-05-31T13:30:00Z"),
            "the value 2024-05-31T13:30:00Z does not fit column t, which has the type timestamp. "
                + "Write it as 2026-12-31T10:30:00, without a zone"
        ),
        ["U+0000 in a text"] = (
            new Compare("name", CompareOperator.Equal, "a\0b"),
            "a text for column name contains U+0000 or half of a UTF-16 pair, which no text can hold"
        ),
        ["a misspelt column"] = (
            new Compare("kidn", CompareOperator.Equal, "a"),
            "table reader_tests.styled_rows has no column kidn. Check the spelling; capital letters count"
        ),
    };

    public static TheoryData<string> CannotBuild => [.. _cannotBuild.Keys];

    private static async Task<MapvoltException> InspectionRefusesAsync(IVectorSource source, LayerDefinition layer)
    {
        var error = await Assert.ThrowsAsync<MapvoltException>(async () => await source.InspectAsync(layer, Ct));
        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Null(error.StaleLayer);
        Assert.StartsWith("A condition is not valid: ", error.InnerException?.Message, StringComparison.Ordinal);
        return error;
    }

    [Theory]
    [MemberData(nameof(CannotBuild))]
    public async Task A_style_condition_the_source_cannot_build_is_refused_at_inspection(string kind)
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var (condition, reason) = _cannotBuild[kind];

        var error = await InspectionRefusesAsync(sources.Get("city"), StyledWith(condition));

        Assert.Equal($"Layer styled, style default, rule 1: A condition is not valid: {reason}.", error.Message);
    }

    [Theory]
    [MemberData(nameof(CannotBuild))]
    public async Task A_filter_the_source_cannot_build_gets_the_same_reason(string kind)
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var (condition, reason) = _cannotBuild[kind];

        var error = await InspectionRefusesAsync(sources.Get("city"), Styled with { Filter = condition });

        Assert.Equal($"Layer styled, filter: A condition is not valid: {reason}.", error.Message);
    }

    // ---- which refusal is reported ----

    private static readonly RowFilter _good = new Compare("kind", CompareOperator.Equal, "a");
    private static readonly RowFilter _orderOnEnum = new Compare("kind", CompareOperator.Greater, "a");
    private static readonly RowFilter _badUuid = new Compare("code", CompareOperator.Equal, "not-a-uuid");

    private static string Reason(RowFilter condition) =>
        _cannotBuild.Values.Single(c => c.Condition.Equals(condition)).Reason;

    [Fact]
    public async Task The_text_names_the_style_and_the_rule_counted_from_one()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var layer = Styled with { StyleConditions = [new("default", 0, _good), new("night", 2, _orderOnEnum)] };

        var error = await InspectionRefusesAsync(sources.Get("city"), layer);

        Assert.Equal(
            $"Layer styled, style night, rule 3: A condition is not valid: {Reason(_orderOnEnum)}.",
            error.Message
        );
    }

    /// <summary>A filter that the source can build does not stand in for the check of the styles.</summary>
    [Fact]
    public async Task A_style_condition_is_refused_also_beside_a_filter_the_source_can_build()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var layer = StyledWith(_orderOnEnum) with { Filter = _good };

        var error = await InspectionRefusesAsync(sources.Get("city"), layer);

        Assert.Equal(
            "Layer styled, style default, rule 1: A condition is not valid: column kind (styled_kind) has no order, "
                + "so it can only be equal or not equal, or one of a list.",
            error.Message
        );
    }

    [Fact]
    public async Task Properties_come_first_then_the_filter_then_the_styles_in_their_order()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var twoBad = Styled with { StyleConditions = [new("default", 0, _badUuid), new("default", 1, _orderOnEnum)] };

        var first = await InspectionRefusesAsync(source, twoBad);
        var filter = await InspectionRefusesAsync(source, twoBad with { Filter = _orderOnEnum });
        var properties = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await source.InspectAsync(twoBad with { Filter = _orderOnEnum, Properties = ["nope"] }, Ct)
        );

        Assert.Equal(
            $"Layer styled, style default, rule 1: A condition is not valid: {Reason(_badUuid)}.",
            first.Message
        );
        Assert.Equal($"Layer styled, filter: A condition is not valid: {Reason(_orderOnEnum)}.", filter.Message);
        Assert.Equal(
            "Layer styled: table reader_tests.styled_rows has no column nope. Change properties.",
            properties.Message
        );
    }

    [Fact]
    public async Task A_column_of_a_style_condition_that_may_not_be_read_is_named_as_for_the_filter()
    {
        await RightsSchema.CreateAsync();
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"{RightsSchema.Berths} GRANT SELECT (berth_no, label, depth, geom) ON berths TO {RightsSchema.Reader};"
        );
        await using var sources = RightsSchema.Sources();
        var source = sources.Get("city");
        var remark = new Compare("remark", CompareOperator.Equal, "x");
        var layer = RightsSchema.Layer(extent: new Box(0, 0, 20, 20), key: ["berth_no"]);
        const string Expected =
            "Layer harbour: the database does not let this server read column remark of rights_tests.berths. "
            + "Grant the user of the connection SELECT (\"remark\") on \"rights_tests\".\"berths\".";

        var filter = await RightsSchema.RefuseAsync(source, layer with { Filter = remark });
        var style = await RightsSchema.RefuseAsync(
            source,
            layer with
            {
                StyleConditions = [new("default", 0, remark)],
            }
        );

        Assert.Equal((ErrorKind.InvalidParameter, Expected), (filter.Kind, filter.Message));
        Assert.Equal((ErrorKind.InvalidParameter, Expected), (style.Kind, style.Message));
    }

    // ---- conditions the source can build ----

    /// <summary>Each condition the source can build, and the rows it draws, read off the rows of the table.</summary>
    private static readonly (RowFilter Condition, long[] Rows)[] _canBuild =
    [
        (new Compare("kind", CompareOperator.Equal, "a"), [1L]),
        (new AnyOf("kind", ["a", "b"]), [1L, 2L]),
        (new Compare("code", CompareOperator.Equal, Uuid), [1L]),
        (new IsNull("address"), [2L]),
        (new Compare("t", CompareOperator.Equal, "2024-05-31T13:30:00"), [1L]),
        (new Compare("id", CompareOperator.Greater, 1L), [2L]),
    ];

    [Fact]
    public async Task Conditions_the_source_can_build_change_no_fact_and_draw_their_rows()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Styled with
        {
            StyleConditions = [.. _canBuild.Select((c, i) => new StyleCondition("default", i, c.Condition))],
        };

        var plain = await source.InspectAsync(Styled, Ct);
        var facts = await source.InspectAsync(layer, Ct);

        Assert.Equal(
            plain with
            {
                Key = [],
                Columns = [],
                Warnings = [],
            },
            facts with
            {
                Key = [],
                Columns = [],
                Warnings = [],
            }
        );
        Assert.Equal(plain.Key, facts.Key);
        Assert.Equal(plain.Columns, facts.Columns);
        Assert.Equal(plain.Warnings, facts.Warnings);
        foreach (var (condition, rows) in _canBuild)
        {
            var answer = await Layers.ReadAsync(source, [Map(layer, facts, condition)], ct: Ct);
            Assert.True(rows.SequenceEqual(answer.Ids()), $"{condition}: {string.Join(", ", answer.Ids())}");
        }
    }

    // ---- a read that still refuses ----

    /// <summary>A map of the layer whose only rule draws the rows that fit the condition.</summary>
    internal static LayerQuery Map(LayerDefinition layer, LayerFacts facts, RowFilter condition) =>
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
        Assert.Contains(Chain(error), m => m.StartsWith("A condition is not valid: ", StringComparison.Ordinal));
        return error;
    }

    private static IEnumerable<string> Chain(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            yield return error.Message;
        }
    }

    /// <summary>
    /// The facts were found without the condition, so the inspection never saw it. An inspection with it would fail
    /// now, so the layer is stale.
    /// </summary>
    [Theory]
    [InlineData("an order on an enum")]
    [InlineData("an order on a uuid")]
    [InlineData("equal on inet")]
    [InlineData("a uuid of the wrong form")]
    public async Task A_condition_the_source_cannot_build_at_a_read_names_the_stale_layer(string kind)
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(Styled, Ct);
        var query = Map(Styled, facts, _cannotBuild[kind].Condition);

        Assert.Equal("styled", (await RefusedAsync(source, query)).StaleLayer);
        Assert.Equal("styled", (await RefusedAsync(source, query)).StaleLayer);

        var plain = Layers.Layer(Table) with { Name = "plain" };
        var answer = await Layers.ReadAsync(
            source,
            [Layers.Query(plain, await source.InspectAsync(plain, Ct))],
            ct: Ct
        );
        Assert.Equal([1L, 2L], answer.Ids());
    }

    /// <summary>An enum gives a column of text, as text did, but the inspection with the condition now refuses it.</summary>
    [Fact]
    public async Task A_column_that_became_an_enum_names_the_stale_layer_and_its_inspection_refuses_the_condition()
    {
        var condition = new Compare("kind", CompareOperator.Greater, "a");
        var errors = await RefusedAfterAsync(
            condition,
            $"ALTER TABLE {Table} ALTER COLUMN kind TYPE {KindType} USING kind::{KindType}",
            [2L]
        );
        Assert.All(errors, error => Assert.Equal("styled", error.StaleLayer));

        await using var sources = ReaderDatabase.Sources();
        var error = await InspectionRefusesAsync(sources.Get("city"), StyledWith(condition));
        Assert.Equal(
            $"Layer styled, style default, rule 1: A condition is not valid: {Reason(condition)}.",
            error.Message
        );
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
        var old = await source.InspectAsync(StyledWith(condition), Ct);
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
