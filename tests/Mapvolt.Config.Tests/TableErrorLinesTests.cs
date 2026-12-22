using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>
/// What the operator reads when tables of one source fail and the source itself answers: one line for each cause, with
/// the layers that have it, at most ten causes and ten names in a line.
/// </summary>
public sealed class TableErrorLinesTests
{
    private const string Secret = "hunter2";
    internal const string Again = " The server tries again by itself.";
    internal const string Zero = "the database reported error 22012 when the server read its table. The log has more.";
    private const string Away = "the database reported error 08001 when the server read its table. The log has more.";

    internal static string[] Names(string start, int count, int from = 1) =>
        [.. Enumerable.Range(from, count).Select(i => $"{start}{i:00}")];

    internal static MapvoltException Failure(LayerDefinition l, string cause, ErrorKind kind = ErrorKind.Busy) =>
        new(kind, $"Source {l.Source}, layer {l.Name}: {cause}", new InvalidOperationException(Secret));

    /// <summary>The lines about sources after a round in which each of these layers of city fails with its cause.</summary>
    internal static async Task<string[]> LinesAsync(IEnumerable<(string Name, string Cause)> layers, string known = "")
    {
        var causes = layers.ToDictionary(l => l.Name, l => l.Cause);
        var world = new SilentSourceWorld { Answer = l => throw Failure(l, causes[l.Name]) };
        var text = Head + string.Concat(causes.Keys.Select(n => $"  {n}: {{ source: city, table: t.x }}\n"));

        var result = await world.CompileActive(text, Known(known));

        Assert.Equal(causes.Count, world.Asked.Length);
        Assert.All(result.Snapshot.Unavailable, l => Assert.Equal(TableSilent, l.Reason));
        Assert.All(result.Warnings, w => Assert.Equal((3, 3, "sources.city"), (w.Line, w.Column, w.Path)));
        Assert.DoesNotContain(Secret, Dump(result.Warnings) + Dump(result.Errors), StringComparison.Ordinal);
        return [.. result.Warnings.Select(w => w.Message)];
    }

    [Theory]
    [InlineData(1, "1 layer is", "")]
    [InlineData(2, "2 layers are", " 1 more layer has the same error: a02.")]
    [InlineData(3, "3 layers are", " 2 more layers have the same error: a02 and a03.")]
    [InlineData(11, "11 layers are", " 10 more layers have the same error: {9} and a11.")]
    [InlineData(12, "12 layers are", " 11 more layers have the same error: {10} and 1 other.")]
    [InlineData(5000, "5,000 layers are", " 4,999 more layers have the same error: {10} and 4,989 others.")]
    public async Task Layers_with_one_cause_share_one_line(int count, string counted, string others)
    {
        others = others
            .Replace("{9}", string.Join(", ", Names("a", 9, from: 2)), StringComparison.Ordinal)
            .Replace("{10}", string.Join(", ", Names("a", 10, from: 2)), StringComparison.Ordinal);

        var lines = await LinesAsync(Names("a", count).Select(n => (n, Zero)));

        Assert.Equal([$"sources.city: {counted} unavailable. Source city, layer a01: {Zero}{others}{Again}"], lines);
    }

    /// <summary>The cause of most layers comes first, although the document begins with another. Ten rounds say the same.</summary>
    [Fact]
    public async Task Each_cause_has_its_line_and_the_order_does_not_depend_on_the_answers()
    {
        var layers = Names("b", 10).Select(n => (n, Away)).Concat(Names("a", 30).Select(n => (n, Zero))).ToArray();
        for (var round = 0; round < 10; round++)
        {
            Assert.Equal(
                [
                    $"sources.city: 40 layers are unavailable. Source city, layer a01: {Zero} 29 more layers have the "
                        + $"same error: {string.Join(", ", Names("a", 10, from: 2))} and 19 others.{Again}",
                    $"sources.city: Source city, layer b01: {Away} 9 more layers have the same error: "
                        + $"{string.Join(", ", Names("b", 8, from: 2))} and b10.",
                ],
                await LinesAsync(layers)
            );
        }
    }

    [Fact]
    public async Task Causes_of_equally_many_layers_have_the_order_of_the_document_and_known_facts_are_counted()
    {
        var lines = await LinesAsync([("roads", Zero), ("lakes", Away)], known: "lakes");

        Assert.Equal(
            [
                "sources.city: 1 layer keeps what is known about its table. 1 layer is unavailable. "
                    + $"Source city, layer roads: {Zero}{Again}",
                $"sources.city: Source city, layer lakes: {Away}",
            ],
            lines
        );
    }

    /// <summary>
    /// Which layers of a dead source were still asked depends on the threads, so only its own error is told. On a running
    /// server also when a new layer, which is refused, had that error.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_that_is_away_keeps_its_one_line_also_after_an_error_of_a_table(bool isRunning)
    {
        const string gone = "the database does not answer. Try again later.";
        using var asked = new SemaphoreSlim(0);
        var world = new SilentSourceWorld
        {
            Answer = l =>
            {
                if (l.Name == "lakes")
                {
                    asked.Release();
                    throw Failure(l, Zero);
                }

                asked.Wait(TestContext.Current.CancellationToken);
                throw Failure(l, gone, ErrorKind.SourceUnavailable);
            },
        };

        var before = await RunningUnavailable.RunningWith(Head + Layer("lakes"), ("lakes", "busy"));
        var text = Head + Layer("lakes") + Layer("ponds");
        var warnings = isRunning
            ? (await world.Compile(text, before)).Warnings
            : (await world.CompileActive(text, known: null)).Warnings;

        Assert.Equal(
            $"sources.city: {(isRunning ? "1 layer is" : "2 layers are")} unavailable. Source city, layer ponds: {gone}",
            Assert.Single(warnings, w => w.Path == "sources.city").Message
        );
    }

    /// <summary>
    /// A full pool names no layer, and one text names a layer that is not its own. Each stands as it is, and no layer
    /// is made up for it or takes its place among those of another cause.
    /// </summary>
    [Fact]
    public async Task A_text_without_its_own_layer_stands_as_it_is()
    {
        const string full = "All connections to source city are in use.";
        const string other = $"Source city, layer d-1: {Zero}";
        var texts = new Dictionary<string, string>
        {
            ["a"] = $"Source city, layer a: {Zero}",
            ["b"] = full,
            ["c"] = full,
            ["d"] = other,
        };

        Assert.Equal(["sources.city: 1 layer is unavailable. " + full], await Lines("b"));
        Assert.Equal(["sources.city: 1 layer is unavailable. " + other], await Lines("d"));
        Assert.Equal(
            [
                $"sources.city: 4 layers are unavailable. {full} 2 layers have this error: b and c.{Again}",
                $"sources.city: Source city, layer a: {Zero}",
                $"sources.city: {other} 1 layer has this error: d.",
            ],
            await Lines("abcd")
        );

        async Task<IEnumerable<string>> Lines(string names)
        {
            var world = Without(ErrorKind.Busy, "city");
            world.Message = l => texts[l.Name];
            var result = await world.CompileActive(Head + string.Concat(names.Select(n => Layer($"{n}"))), known: null);
            return result.Warnings.Select(w => w.Message);
        }
    }

    /// <summary>The new layer has its own entry among the errors. The numbers and the names of the source agree without it.</summary>
    [Theory]
    [InlineData(true, Zero)]
    [InlineData(false, Zero)]
    [InlineData(true, Away)]
    [InlineData(false, Away)]
    public async Task A_refused_new_layer_is_only_among_the_errors(bool isFirst, string cause)
    {
        var old = Layer("lakes") + Layer("ponds") + Layer("roads");
        var running = await RunningUnavailable.RunningWith(Head + old, ("lakes", "busy"), ("ponds", "dropped"));
        var world = new SilentSourceWorld { Answer = l => throw Failure(l, l.Name == "added" ? cause : Zero) };

        var result = await world.Compile(Head + (isFirst ? Layer("added") + old : old + Layer("added")), running);

        Assert.Equal(
            $"layers.added: this layer is new or changed, and its table cannot be checked now. Source city, layer added: {cause}",
            Assert.Single(result.Errors).Message
        );
        Assert.Equal(
            "sources.city: 1 layer keeps what is known about its table. 2 layers are unavailable. Source city, layer "
                + $"lakes: {Zero} 2 more layers have the same error: ponds and roads.",
            Assert.Single(result.Warnings, w => w.Path == "sources.city").Message
        );
        Assert.DoesNotContain(result.Warnings, w => w.Message.Contains("added", StringComparison.Ordinal));
    }

    /// <summary>
    /// The failure of the new layer stands first and has a cause to show, that of the other layer has none. The line is
    /// about the other layer all the same.
    /// </summary>
    [Fact]
    public async Task A_refused_new_layer_lends_its_error_to_no_other_layer()
    {
        const string full = "All connections to source city are in use.";
        var running = await RunningUnavailable.RunningWith(Head + Layer("lakes"), ("lakes", "busy"));
        var world = new SilentSourceWorld
        {
            Answer = l => throw (l.Name == "added" ? Failure(l, Zero) : new MapvoltException(ErrorKind.Busy, full)),
        };

        var result = await world.Compile(Head + Layer("added") + Layer("lakes"), running);

        Assert.Equal("layers.added", Assert.Single(result.Errors).Path);
        Assert.Equal(
            $"sources.city: 1 layer is unavailable. {full}",
            Assert.Single(result.Warnings, w => w.Path == "sources.city").Message
        );
    }
}
