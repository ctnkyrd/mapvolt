using System.Collections.Immutable;
using Mapvolt.Core;
using static Mapvolt.Host.Tests.LoopRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What the inspection of a table warns about reaches the log: once for each change, what matters most first, and in
/// few lines for many layers. The texts are those that the PostGIS source writes.
/// </summary>
public sealed class InspectionWarningTests
{
    private const string EveryRole =
        "every role may create objects in schema \"public\", which holds PostGIS. One of them could add a function there that stops this layer. Check first that no application creates objects in this schema. Then run REVOKE CREATE ON SCHEMA \"public\" FROM PUBLIC;";

    // The sentence that the host adds to the first of many.
    internal static string More(string count, string layers, string names) =>
        $" {count} more warnings of this kind, in {layers}: {names}.";

    internal static string Index(string table) =>
        $"No spatial index on \"t\".\"{table}\": every map reads the whole table. Run CREATE INDEX ON \"t\".\"{table}\" USING gist (\"geom\").";

    internal static string Statistics(string table) =>
        $"No statistics for \"t\".\"{table}\": row counts are guesses. Run ANALYZE \"t\".\"{table}\".";

    private static string Closed(string column) =>
        $"the server may not read column \"{column}\", so WFS does not publish it. Grant SELECT on it only if it may be public, or list the wanted columns in `properties`.";

    internal static string Line(string layer, string text) => $"Configuration: layers.{layer}: {text}";

    private static async Task<LayerFacts> With(LayerDefinition layer, params ImmutableArray<string> warnings) =>
        (await Fits(layer)) with
        {
            Warnings = warnings,
        };

    private static Task<LayerFacts> Writers(LayerDefinition l) => With(l, $"Layer {l.Name}: {EveryRole}");

    /// <summary>The warnings at the start of a document whose tables answer with <paramref name="warnings"/>.</summary>
    private static async Task<string[]> AtTheStartAsync(string document, Func<LayerDefinition, string[]> warnings)
    {
        await using var rig = await LoadRig.StartAsync(document, answer: l => With(l, [.. warnings(l)]));
        Assert.StartsWith("Configuration loaded", rig.Lines[^1].Text, StringComparison.Ordinal);
        return rig.Warnings;
    }

    /// <summary>Signs that nobody sees stand as their numbers: others choose the names of tables.</summary>
    [Fact]
    public async Task Each_kind_is_logged_before_the_configuration_is_loaded_and_what_matters_most_comes_first()
    {
        string[] texts =
        [
            "Layer lakes: " + EveryRole,
            Index("a\u001b[31m\u202eb"),
            "Layer lakes: " + Closed("secret"),
            "No unique index shows that key (id) is unique and never NULL, so pages of WFS can repeat or skip rows with equal keys.",
            "Key (doc) of t.lakes has a column whose type has no order, such as json, xml or point, so the layer cannot be offered over WFS. Name another key.",
            "No key in \"t\".\"lakes\": WFS does not offer this layer. Name one with key, or create a primary key.",
            "Column geom holds TIN surfaces, which are not drawn.",
            "The extent of t.lakes is not known, so WMS announces the area of use of EPSG:3857 and WFS no box. Set extent for this layer.",
            Statistics("lakes"),
            "Something new.",
        ];

        var said = await AtTheStartAsync(Document, l => l.Name == "lakes" ? [.. texts.Reverse()] : []);
        (texts[0], texts[1], texts[2]) = (EveryRole, Index(@"a\u001B[31m\u202Eb"), Closed("secret"));
        Assert.Equal(texts.Select(t => Line("lakes", t)), said);
    }

    [Theory]
    [InlineData(10, null)]
    [InlineData(11, "l2, l3, l4, l5, l6, l7, l8, l9, l10 and l11")]
    [InlineData(12, "l2, l3, l4, l5, l6, l7, l8, l9, l10, l11 and 1 other")]
    public async Task More_than_10_warnings_of_a_kind_are_one_line_with_the_first_in_full(int layers, string? names)
    {
        var said = await AtTheStartAsync(Many(layers), l => [Index(l.Name)]);
        Assert.Equal(
            names is null
                ? Enumerable.Range(1, layers).Select(i => Line($"l{i}", Index($"l{i}")))
                : [Line("l1", Index("l1")) + More($"{layers - 1}", $"{layers - 1} layers", names)],
            said
        );
    }

    /// <summary>Several closed columns of one table count one layer.</summary>
    [Fact]
    public async Task Of_5000_layers_one_missing_index_is_a_line_of_its_own_before_the_missing_statistics()
    {
        string[] columns = [.. Enumerable.Range(1, 12).Select(i => $"Layer l4999: {Closed($"c{i}")}")];
        var said = await AtTheStartAsync(Many(5000), l =>
            l.Name == "l4999" ? [Statistics(l.Name), .. columns, Index(l.Name)] : [Statistics(l.Name)]
        );

        const string Names = "l2, l3, l4, l5, l6, l7, l8, l9, l10, l11 and 4,989 others";
        var many = Line("l1", Statistics("l1")) + More("4,999", "4,999 layers", Names);
        var closed = Line("l4999", Closed("c1")) + More("11", "1 layer", "l4999");
        Assert.Equal([Line("l4999", Index("l4999")), closed, many], said);
    }

    /// <summary>A line for each source, and one for 11, the first with two layers. A late layer does not repeat it.</summary>
    [Fact]
    public async Task A_schema_that_others_may_write_to_is_one_line_for_each_source()
    {
        await using var few = await LoadRig.StartAsync(Document, answer: Writers);
        await using var many = await LoadRig.StartAsync(Many(12), answer: Writers);
        var document = Many(12).Replace("  l12: { source: city", "  l12: { source: s1", StringComparison.Ordinal);
        for (var i = 1; i <= 11; i++)
        {
            document = document
                .Replace($"  l{i}: {{ source: city", $"  l{i}: {{ source: s{i}", StringComparison.Ordinal)
                .Replace("  land:", $"  s{i}: {{ type: postgis, connection: \"env:A\" }}\n  land:");
        }
        await using var sources = await LoadRig.StartAsync(document, answer: Writers);
        await using var late = await LoadRig.StartAsync(
            Document,
            // Busy and not Silent: after that one, lakes may not be asked in the same round.
            answer: l => l.Name == "roads" ? Fails(ErrorKind.Busy) : Writers(l),
            keepRunning: true
        );
        late.Answer = Writers;
        await late.LastRoundAsync("can be drawn now: roads");

        const string Names = "l2, l3, l4, l5, l6, l7, l8, l9, l10 and l11";
        var (lakes, parks, l1) = (Line("lakes", EveryRole), Line("parks", EveryRole), Line("l1", EveryRole));
        Assert.Equal([$"{lakes} 1 more layer of source city is at the same risk.", parks], few.Warnings);
        Assert.Equal([$"{l1} 11 more layers of source city are at the same risk."], many.Warnings);
        Assert.Equal(
            [$"{l1} 1 more layer of source s1 is at the same risk." + More("10", "10 layers", Names)],
            sources.Warnings
        );
        Assert.Equal([lakes, parks], late.Warnings.Where(w => w.Contains("every role", StringComparison.Ordinal)));
    }

    /// <summary>
    /// What a later round warned about that asked <paramref name="layer"/>, and parks, whose table has no fault. Parks is
    /// to be asked again at the end, so that the loop sleeps on the clock when the round is over, and not before.
    /// </summary>
    internal static async Task<string[]> RoundAsync(
        SilentRig rig,
        string layer,
        Func<LayerDefinition, Task<LayerFacts>> answer
    )
    {
        int Asked() => rig.Inspections.Count(i => i.Layer == layer);
        var (lines, asked) = (rig.Log.Lines.Length, Asked());
        rig.Inspect = (l, _) => l.Name == layer ? answer(l) : Fits(l);
        rig.State.LayerStale(layer);
        await rig.RestAsync();
        rig.Clock.Advance(SnapshotLoader.RetryEvery);
        await UntilAsync(() => Asked() > asked, $"the inspection of {layer}");
        rig.State.LayerStale("parks");
        await rig.RestAsync();
        return [.. rig.Log.Lines[lines..].Select(l => l.Text).Where(t => t.StartsWith("Configuration: "))];
    }

    private static Task<string[]> RoundAsync(SilentRig rig, string layer, params ImmutableArray<string> warnings) =>
        RoundAsync(rig, layer, l => With(l, warnings));

    /// <summary>
    /// The snapshot keeps the old warnings of a layer that a round does not ask. The compiler adds its warning about 33
    /// conditions to the facts, and the document has said it with its own line.
    /// </summary>
    [Fact]
    public async Task A_later_round_says_only_what_is_new_and_says_it_again_when_it_came_back()
    {
        var (index, statistics, roles) = (Index("lakes"), Statistics("lakes"), $"Layer lakes: {EveryRole}");
        var rules = Enumerable.Range(1, 33).Select(i => $"{{ when: {{ cls: {i} }}, fill: \"#d02010\" }}");
        var styles = $"[cls], styles: {{ default: {{ rules: [ {string.Join(", ", rules)} ] }} }} }}\n  parks";
        await using var rig = await SilentRig.StartAsync(
            Document.Replace("[cls] }\n  parks", styles, StringComparison.Ordinal),
            inspect: (l, _) => l.Name == "lakes" ? With(l, index) : Fits(l)
        );

        Assert.Empty(await RoundAsync(rig, "lakes", index));
        Assert.Empty(await RoundAsync(rig, "lakes", index));
        Assert.Equal([Line("lakes", statistics)], await RoundAsync(rig, "lakes", index, statistics));
        Assert.Empty(await RoundAsync(rig, "lakes", statistics));
        Assert.Equal([Line("roads", Index("roads"))], await RoundAsync(rig, "roads", Index("roads")));
        Assert.Equal([Line("lakes", index)], await RoundAsync(rig, "lakes", index, statistics));
        Assert.Equal([Line("lakes", EveryRole)], await RoundAsync(rig, "lakes", index, statistics, roles));
        Assert.Empty(await RoundAsync(rig, "lakes", index, statistics, roles));
        Assert.Empty(await RoundAsync(rig, "lakes", index, statistics));
        Assert.Equal([Line("lakes", EveryRole)], await RoundAsync(rig, "lakes", index, statistics, roles));
        Assert.Single(rig.Log.Lines, l => l.Text.Contains("33 different conditions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_document_gives_its_errors_and_no_warning_of_the_inspection()
    {
        var rig = new LoopRig(l => l.Name == "lakes" ? MissesColumn(l) : With(l, Index(l.Name)));
        await rig.StartAsync();
        await UntilAsync(() => rig.Stopped, "the process ends");
        await rig.StopWithinASecondAsync();
        Assert.Contains("has no column", rig.Errors.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("spatial index", rig.Errors + string.Join('\n', rig.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_start_page_and_the_state_do_not_hold_the_warnings()
    {
        await using var load = await LoadRig.StartAsync(Document, answer: l => With(l, Index(l.Name)));
        await using var host = await AccessHost.StartAsync(withKeys: false);
        host.Activate(load.State.Current!);
        Assert.DoesNotMatch("spatial index|\"t\"|&quot;t&quot;", (await host.GetAsync("/")).Body);
        Assert.DoesNotMatch("spatial index|\"t\"", (await host.GetAsync("/health/ready")).Body);
    }
}
