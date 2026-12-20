using System.Collections.Concurrent;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>
/// The <c>when</c> of every rule reaches the source with the definition of the layer, so that the source can refuse a
/// condition it cannot build when it inspects the layer, and not on every map. A refusal is an error of the document
/// at the name of the layer. Old facts of a silent source are kept only if they were found for the same conditions or
/// for more.
/// </summary>
public sealed class StyleConditionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Refusal = "Layer parcels, style default, rule 1: A condition is not valid: X.";

    /// <summary>Line 6, column 3 is the name <c>parcels</c>.</summary>
    private static string Parcels(string rules) =>
        Head + Layer("parcels", body: $"    styles:\n      default:\n        rules:\n{rules}");

    private const string KindIsA = "          - { when: { kind: a }, fill: \"#d05040\" }\n";
    private const string KindAfterA = "          - { when: { kind: { gt: a } }, fill: \"#d05040\" }\n";
    private const string KindIsNotA = "          - { when: { kind: { ne: a } }, fill: \"#d05040\" }\n";
    private const string Plain = "          - { fill: \"#b08060\" }\n";

    private static LayerFacts KindFacts(long rows) =>
        FakeSource.Facts([
            new AttributeColumn("id", AttributeType.Int64),
            new AttributeColumn("kind", AttributeType.Text),
        ]) with
        {
            EstimatedRows = rows,
        };

    private static string Lines(CompileResult result) => string.Join("\n", result.Errors.Concat(result.Warnings));

    // ---- the Binder ----

    [Fact]
    public async Task The_conditions_of_all_rules_of_all_styles_reach_the_definition_in_the_order_of_the_document()
    {
        const string Text = """
            version: 1
            sources:
              city: { type: postgis, connection: env:CITY_DB }
            layers:
              parcels:
                source: city
                table: t.parcels
                styles:
                  default:
                    rules:
                      - when: { kind: a }
                        fill: "#d05040"
                      - fill: "#b08060"
                      - when: { pop: { gt: 5 } }
                        fill: "#d05040"
                  night:
                    rules:
                      - when: { x: null }
                        fill: "#000000"
              bare:
                source: city
                table: t.bare
            """;
        var document = Parse(Text);

        Assert.Equal(
            [
                new StyleCondition("default", 0, new Compare("kind", CompareOperator.Equal, "a")),
                new StyleCondition("default", 2, new Compare("pop", CompareOperator.Greater, 5L)),
                new StyleCondition("night", 0, new IsNull("x")),
            ],
            document.Layers[0].StyleConditions
        );
        Assert.False(document.Layers[1].StyleConditions.IsDefault);
        Assert.Empty(document.Layers[1].StyleConditions);

        var source = new FakeSource
        {
            Behaviour = (_, _) =>
                ValueTask.FromResult(
                    FakeSource.Facts([
                        new AttributeColumn("kind", AttributeType.Text),
                        new AttributeColumn("pop", AttributeType.Int64),
                        new AttributeColumn("x", AttributeType.Text),
                    ])
                ),
        };
        var result = await SnapshotCompiler.CompileAsync(
            document,
            1,
            new FakeSources(source),
            new FakeProjection(),
            Ct
        );

        Assert.True(result.IsValid, Lines(result));
        var compiled = result.Snapshot.Layers["parcels"];
        Assert.Equal(
            compiled.Conditions.Select(Canonical.Filter).Order(StringComparer.Ordinal),
            compiled.Definition.StyleConditions.Select(c => Canonical.Filter(c.Condition)).Order(StringComparer.Ordinal)
        );
    }

    /// <summary>The compiled layer keeps a shared condition once; the definition lists it for each of its rules.</summary>
    [Fact]
    public void A_condition_of_two_rules_is_listed_for_each_rule()
    {
        var layer = Parse(Parcels(KindIsA + Plain + KindIsA)).Layers[0];

        Assert.Equal([("default", 0), ("default", 2)], layer.StyleConditions.Select(c => (c.Style, c.Rule)));
        Assert.All(layer.StyleConditions, c =>
            Assert.Equal(new Compare("kind", CompareOperator.Equal, "a"), c.Condition)
        );
    }

    // ---- the digest ----

    /// <summary>
    /// The conditions repeat what the styles say, so no digest changes. The values were computed with the code of
    /// public main before the definition carried the conditions.
    /// </summary>
    [Fact]
    public async Task The_digests_of_the_example_of_the_specification_do_not_change()
    {
        var document = Parse(Example.Text);

        Assert.Equal("0569194276c12a378b1f686f88966916d085326d99989fd55f8bbb7a933d1449", document.Digest);

        var result = await SnapshotCompiler.CompileAsync(
            document,
            1,
            new FakeSources(FakeSource.ForExample()),
            new FakeProjection(),
            Ct
        );
        Assert.True(result.IsValid, Lines(result));
        Assert.Equal(
            [
                ("parcels", "42a262ff7e16368351fe6653aa10a7fceb1fb498d5ca41cdfbafc4cff8fee4fc"),
                ("roads", "9c2aae7e450c9f0c0b6db0a710ab9bdb7c551e3552aad5fa8fb8cebde01f8d01"),
                ("stops", "d76231a29ad6caf37d7165ee18f13903fcb0607810cb258604c5c8759e4f207f"),
            ],
            result.Snapshot.InOrder.Select(l => (l.Definition.Name, l.BuildDigest))
        );
    }

    // ---- a refusal of the source ----

    /// <summary>A source that refuses any layer with conditions, as the PostGIS source does with one it cannot build.</summary>
    private static (SilentSourceWorld World, ConcurrentQueue<LayerDefinition> Asked) Refusing()
    {
        var asked = new ConcurrentQueue<LayerDefinition>();
        var world = new SilentSourceWorld
        {
            Answer = layer =>
            {
                asked.Enqueue(layer);
                return layer.StyleConditions.IsDefaultOrEmpty
                    ? KindFacts(RowsNow)
                    : throw new MapvoltException(ErrorKind.InvalidParameter, Refusal);
            },
        };
        return (world, asked);
    }

    [Fact]
    public async Task A_condition_the_source_refuses_is_one_error_of_the_document_at_the_name_of_the_layer()
    {
        var (world, asked) = Refusing();

        var result = await world.Compile(Parcels(KindIsA + Plain), running: null);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal(new ConfigurationError(6, 3, "layers.parcels", $"layers.parcels: {Refusal}"), error);
        var layer = Assert.Single(asked);
        Assert.Equal(
            [new StyleCondition("default", 0, new Compare("kind", CompareOperator.Equal, "a"))],
            layer.StyleConditions
        );
    }

    [Fact]
    public async Task A_condition_the_source_refuses_makes_the_layer_a_misfit_of_a_running_server()
    {
        var (world, _) = Refusing();
        var text = Parcels(KindIsA + Plain);
        var refused = await world.Compile(text, running: null);

        var result = await world.CompileActive(text, known: null);

        Assert.Equal(["parcels"], result.Misfits);
        Assert.Equal(DoesNotFit, Assert.Single(result.Snapshot.Unavailable).Reason);
        Assert.Equal(refused.Errors, result.Errors);
        Assert.Equal($"layers.parcels: {Refusal}", Assert.Single(result.Errors).Message);
    }

    // ---- a later revision while the source is silent ----

    private static async Task<RunningConfiguration> RunningWithKind(string text)
    {
        var world = new SilentSourceWorld { Answer = _ => KindFacts(RowsBefore) };
        var result = await world.Compile(text, null, revision: 1);
        Assert.True(result.IsValid, Lines(result));
        return new RunningConfiguration(Parse(text), result.Snapshot);
    }

    /// <summary>The message of the silent source, as the world gives it for the layer it asked.</summary>
    private const string KeepsFacts =
        "sources.city: 1 layer keeps what is known about its table. Source city, layer parcels: the database does "
        + "not answer. Try again later.";

    public static readonly TheoryData<string, string> StyleChanges = new()
    {
        { "a rule with a new condition", KindIsA + KindAfterA + Plain },
        { "a condition that is changed", KindIsNotA + Plain },
        { "only the colour", KindIsA.Replace("#d05040", "#40d050", StringComparison.Ordinal) + Plain },
        { "the rule with the condition removed", Plain },
        { "the condition in another rule", Plain + KindIsA },
        {
            "the condition in another style",
            Plain + "      night:\n        rules:\n" + KindIsA.Replace("#d05040", "#000000", StringComparison.Ordinal)
        },
    };

    /// <summary>
    /// Styles are no part of the question to the source, so a style can be changed while its database is down. A new
    /// condition is then checked against the old facts only; the source checks it when it answers.
    /// </summary>
    [Theory]
    [MemberData(nameof(StyleChanges))]
    public async Task A_style_change_keeps_the_old_facts_while_the_source_is_silent(string change, string rules)
    {
        var running = await RunningWithKind(Parcels(KindIsA + Plain));
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(Parcels(rules), running);

        Assert.True(result.IsValid, $"{change}: {Lines(result)}");
        Assert.Equal(RowsBefore, result.Snapshot.Layers["parcels"].Facts.EstimatedRows);
        Assert.Equal(["city"], result.SilentSources);
        Assert.Equal(["parcels"], result.Unchecked);
        Assert.Equal(KeepsFacts, Assert.Single(result.Warnings).Message);
    }

    /// <summary>The source answers again and refuses the new condition, so the layer is switched off.</summary>
    [Fact]
    public async Task A_condition_accepted_while_the_source_was_silent_makes_the_layer_a_misfit_when_it_answers()
    {
        var text = Parcels(KindIsA + KindAfterA + Plain);
        var silent = await Without(ErrorKind.SourceUnavailable, "city")
            .Compile(text, await RunningWithKind(Parcels(KindIsA + Plain)));
        Assert.True(silent.IsValid, Lines(silent));
        var known = new Dictionary<string, LayerFacts> { ["parcels"] = silent.Snapshot.Layers["parcels"].Facts };
        var (world, asked) = Refusing();

        var result = await world.CompileActive(text, known, new HashSet<string>(["parcels"]));

        Assert.Equal(["parcels"], result.Misfits);
        Assert.Equal(DoesNotFit, Assert.Single(result.Snapshot.Unavailable).Reason);
        Assert.Equal($"layers.parcels: {Refusal}", Assert.Single(result.Errors).Message);
        Assert.Equal(2, Assert.Single(asked).StyleConditions.Length);
    }

    [Fact]
    public async Task A_new_condition_is_checked_by_the_one_inspection_that_a_source_which_answers_gets_anyway()
    {
        var running = await RunningWithKind(Parcels(KindIsA + Plain));
        var asked = new ConcurrentQueue<LayerDefinition>();
        var world = new SilentSourceWorld
        {
            Answer = layer =>
            {
                asked.Enqueue(layer);
                return KindFacts(RowsNow);
            },
        };

        var result = await world.Compile(Parcels(KindIsA + KindAfterA + Plain), running);

        Assert.True(result.IsValid, Lines(result));
        Assert.Equal(["parcels"], world.Asked);
        Assert.Equal(
            [
                new StyleCondition("default", 0, new Compare("kind", CompareOperator.Equal, "a")),
                new StyleCondition("default", 1, new Compare("kind", CompareOperator.Greater, "a")),
            ],
            Assert.Single(asked).StyleConditions
        );
    }

    // ---- what stays ----

    /// <summary>The check by type of the configuration still holds for a source that builds every condition.</summary>
    [Fact]
    public async Task A_value_of_a_condition_that_does_not_fit_the_column_keeps_its_text_and_position()
    {
        var source = new FakeSource().AddTable("t.parcels", ("pop", AttributeType.Int64));
        var text = Parcels("          - when: { pop: abc }\n            fill: \"#d05040\"\n");

        var result = await SnapshotCompiler.CompileAsync(
            Parse(text),
            1,
            new FakeSources(source),
            new FakeProjection(),
            Ct
        );

        var error = Assert.Single(result.Errors);
        Assert.Equal(
            new ConfigurationError(
                12,
                26,
                "layers.parcels.styles.default.rules[0].when.pop",
                "layers.parcels.styles.default.rules[0].when.pop: the value \"abc\" does not fit column \"pop\" of "
                    + "layer parcels, which holds whole numbers. Write a whole number."
            ),
            error
        );
    }
}
