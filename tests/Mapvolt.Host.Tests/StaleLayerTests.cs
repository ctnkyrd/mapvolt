using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.LoopRig;
using static Mapvolt.Host.Tests.SilentRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A read that ends because the table of one layer no longer fits the facts of that layer says nothing about the
/// source: it is no doubt, the source stays up, and no question is asked. The loop inspects that layer again within
/// one pace of 5 s after the end of its last round. The first round of every test ends at 0 s on the clock, and the
/// first error comes before the clock moves, so that the end of that round is at 0 s whenever the loop takes it. The
/// clock moves again only once the loop sleeps on it.
/// </summary>
public sealed class StaleLayerTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    /// <summary>What a source says when the table of a layer no longer fits: no inner exception, and the layer named.</summary>
    private static MapvoltException Stale(string layer, Exception? inner = null) =>
        new(
            ErrorKind.SourceUnavailable,
            $"Source city, layer {layer}: the table has changed since the configuration was loaded. "
                + "Ask the operator to check it.",
            inner
        )
        {
            StaleLayer = layer,
        };

    private static string InspectedAgain(string layer) =>
        $"Layer {layer} no longer fits what was known of its table. It is inspected again.";

    /// <summary>When the loop inspected this layer after the first round. Questions do not count.</summary>
    private static double[] Rechecks(SilentRig rig, string layer) =>
        [.. rig.Inspections.Where(i => i.Layer == layer && !i.IsQuestion && i.At > 0).Select(i => i.At)];

    private static string[] Said(SilentRig rig, string start) =>
        [
            .. rig
                .Log.Lines.Where(l => l.Text.StartsWith(start, StringComparison.Ordinal))
                .Select(l => $"{l.Level}: {l.Text}"),
        ];

    private static async Task<LayerFacts> In4326(LayerDefinition layer) =>
        (await Fits(layer)) with
        {
            Crs = new ClosedFormProjection().Resolve("EPSG:4326"),
            Extent = new Box(32.3, 39.8, 32.4, 39.9),
        };

    /// <summary>Moves the clock to 5 s and waits until the loop inspected a layer or asked a question.</summary>
    private static async Task UntilTheRoundAt5Async(SilentRig rig, string layer)
    {
        await rig.RestAsync();
        await rig.StepAsync(4 - (int)rig.Now);
        Assert.Empty(Rechecks(rig, layer)); // not before the pace
        rig.Clock.Advance(Second);
        await UntilAsync(
            () => Rechecks(rig, layer).Length > 0 || rig.Questions().Length > 0,
            $"the check of {layer} at 5 s"
        );
        Assert.Empty(rig.Questions());
    }

    [Fact]
    public async Task A_stale_layer_is_no_outage_and_brings_no_question()
    {
        await using var rig = await StartAsync();
        rig.Read = (_, _) => Throws(Stale("lakes"));
        rig.Clock.Advance(Second);

        var error = await rig.MapAsync("lakes");

        Assert.Equal("lakes", Assert.IsType<MapvoltException>(error).StaleLayer);
        Assert.True(rig.State.Works("city"), "city counts as doubtful after a stale layer.");
        Assert.Empty(rig.State.DownSources);
        Assert.False(rig.State.IsDegraded);
        await rig.StepAsync(10);
        Assert.Empty(rig.Questions());
        Assert.Equal("ready", rig.State.Status);
    }

    /// <summary>New facts give a new snapshot with them; the same facts keep the snapshot, and so the Capabilities.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_loop_inspects_the_stale_layer_once_within_one_pace(bool newFacts)
    {
        await using var rig = await StartAsync(inspect: (l, _) => newFacts && l.Name == "lakes" ? In4326(l) : Fits(l));
        var before = rig.State.Current!;
        rig.Inspect = (l, _) => Fits(l);
        rig.Read = (_, _) => Throws(Stale("lakes"));
        await rig.MapAsync("lakes");

        await UntilTheRoundAt5Async(rig, "lakes");
        if (newFacts)
        {
            await UntilAsync(() => !ReferenceEquals(before, rig.State.Current), "the snapshot with the new facts");
        }
        await rig.StepAsync(10);

        Assert.Equal([5.0], Rechecks(rig, "lakes"));
        Assert.Empty(Rechecks(rig, "roads"));
        Assert.Empty(rig.Questions());
        var now = rig.State.Current!;
        if (newFacts)
        {
            Assert.NotSame(before, now);
            Assert.Equal("EPSG:3857", now.Layers["lakes"].Facts.Crs.Id);
        }
        else
        {
            Assert.Same(before, now);
        }
    }

    [Fact]
    public async Task A_thousand_stale_errors_within_one_pace_bring_one_inspection()
    {
        await using var rig = await StartAsync();
        rig.Read = (_, _) => Throws(Stale("lakes"));
        await Task.WhenAll(Enumerable.Range(0, 500).Select(_ => rig.MapAsync("lakes")));
        await rig.RestAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        await Task.WhenAll(Enumerable.Range(0, 500).Select(_ => rig.MapAsync("lakes")));

        await UntilTheRoundAt5Async(rig, "lakes");
        await rig.StepAsync(15);

        Assert.Equal([5.0], Rechecks(rig, "lakes"));
        Assert.Equal([$"Information: {InspectedAgain("lakes")}"], Said(rig, "Layer "));
    }

    [Fact]
    public async Task A_stale_error_for_a_name_that_the_document_lacks_is_ignored()
    {
        await using var rig = await StartAsync();
        var lines = rig.Log.Lines.Length;
        rig.Read = (_, _) => Throws(Stale("nowhere"));
        rig.Clock.Advance(Second);

        Assert.Equal("nowhere", Assert.IsType<MapvoltException>(await rig.MapAsync("lakes")).StaleLayer);
        await rig.StepAsync(20);

        string[] later = [.. rig.Inspections.Where(i => i.At > 0).Select(i => $"{i.Layer} at {i.At} s")];
        Assert.Empty(later);
        Assert.Empty(rig.Log.Lines[lines..].Select(l => $"{l.Level}: {l.Text}"));
    }

    /// <summary>A layer that is off is inspected at the pace of layers that do not fit, every 60 s, and not sooner.</summary>
    [Fact]
    public async Task A_stale_error_for_a_layer_that_is_off_is_ignored()
    {
        var busy = new MapvoltException(ErrorKind.Busy, "All connections of source city are in use.");
        await using var rig = await StartAsync(inspect: (l, _) => l.Source == "city" ? Fails(busy) : Fits(l));
        rig.Inspect = (l, _) => l.Name == "lakes" ? MissesColumn(l) : Fits(l);
        await rig.PassUntilAsync(
            () => rig.State.Current!.Layers.ContainsKey("roads"),
            10,
            "roads drawn and lakes switched off"
        );
        Assert.Equal(["lakes"], rig.State.Current!.Unavailable.Select(u => u.Definition.Name));
        await UntilAsync(() => rig.Clock.Waits.Contains(TimeSpan.FromSeconds(60)), "the pace of a misfit");
        var (inspections, lines, at) = (rig.Inspections.Length, rig.Log.Lines.Length, rig.Now);

        rig.Read = (_, _) => Throws(Stale("lakes"));
        rig.Clock.Advance(Second);
        Assert.Equal("lakes", Assert.IsType<MapvoltException>(await rig.MapAsync("roads")).StaleLayer);
        await rig.StepAsync(20);

        Assert.Empty(rig.Inspections[inspections..].Select(i => $"{i.Layer} at {i.At} s, after the round at {at} s"));
        Assert.Empty(rig.Log.Lines[lines..].Select(l => $"{l.Level}: {l.Text}"));
    }

    /// <summary>The database itself answered, so the error ends a doubt as before; it is still no outage.</summary>
    [Fact]
    public async Task A_stale_error_with_an_SQLSTATE_is_an_answer_while_a_question_runs()
    {
        await using var rig = await ActiveAsync();
        rig.State.SourceSilent("city");
        Assert.True(rig.State.BeginQuestion("city"));
        rig.Read = (_, _) => Throws(Stale("lakes", new Sql("42703")));

        await rig.MapAsync("lakes");

        Assert.Empty(rig.State.DownSources);
        Assert.True(rig.State.Works("city"));
        Assert.False(rig.State.Refuse("city"));
        Assert.Equal(["lakes"], rig.State.TakeStaleLayers().ToArray());
        Assert.Empty(rig.State.TakeStaleLayers().ToArray());
    }

    [Fact]
    public async Task A_stale_error_with_an_SQLSTATE_brings_the_inspection_too()
    {
        await using var rig = await StartAsync();
        rig.Read = (_, _) => Throws(Stale("lakes", new Sql("42703")));
        await rig.MapAsync("lakes");

        await UntilTheRoundAt5Async(rig, "lakes");

        Assert.Equal([5.0], Rechecks(rig, "lakes"));
        Assert.Empty(rig.State.DownSources);
    }

    /// <summary>Neither an answer nor a doubt: a question that then fails still refuses the source.</summary>
    [Fact]
    public async Task A_stale_error_without_an_SQLSTATE_is_no_answer_while_a_question_runs()
    {
        await using var rig = await ActiveAsync();
        rig.State.SourceSilent("city");
        Assert.True(rig.State.BeginQuestion("city"));
        rig.Read = (_, _) => Throws(Stale("lakes"));

        await rig.MapAsync("lakes");

        Assert.True(rig.State.Refuse("city"));
        Assert.True(rig.State.IsRefused("city"));
    }

    /// <summary>A refused source is only asked; its layers are inspected again in the round in which it answers.</summary>
    [Fact]
    public async Task A_stale_layer_of_a_refused_source_waits_until_the_source_answers()
    {
        await using var rig = await StartAsync();
        rig.Inspect = (l, _) => l.Source == "city" ? Fails(Silent()) : Fits(l);
        rig.Read = (_, _) => Throws(Silent());
        await rig.MapAsync("lakes");
        await rig.RestAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => rig.State.IsRefused("city"), "the refusal at 5 s");
        await rig.RestAsync();

        rig.Clock.Advance(Second);
        rig.State.LayerStale("lakes");
        await rig.StepAsync(3);
        rig.Clock.Advance(Second);
        await UntilAsync(() => rig.Questions().Length == 2, "the question at 10 s");
        await rig.RestAsync();
        await rig.StepAsync(4);
        string[] early =
        [
            .. rig.Inspections.Where(i => !i.IsQuestion && i.At > 0).Select(i => $"{i.Layer} at {i.At} s"),
        ];
        Assert.Empty(early);

        rig.Inspect = (l, _) => Fits(l);
        rig.Read = (_, _) => Answers();
        rig.Clock.Advance(Second);
        await UntilAsync(() => Rechecks(rig, "lakes").Length > 0, "the check of lakes when city answers");
        await rig.StepAsync(10);

        Assert.Equal([15.0], Rechecks(rig, "lakes"));
        Assert.Equal([5.0, 10.0, 15.0], rig.AskedAt());
        Assert.False(rig.State.IsRefused("city"));
    }

    /// <summary>A question that ends Busy leaves the source doubtful: the stale layer waits for the next answer.</summary>
    [Fact]
    public async Task A_stale_layer_of_a_doubtful_source_waits_until_the_source_answers()
    {
        var busy = new MapvoltException(ErrorKind.Busy, "All connections of source city are in use.");
        await using var rig = await StartAsync();
        rig.Inspect = (l, _) => l.Source == "city" ? Fails(busy) : Fits(l);
        rig.Read = (_, _) => Throws(Silent());
        await rig.MapAsync("lakes");
        await rig.RestAsync();
        rig.Read = (_, _) => Throws(Stale("lakes"));
        rig.Clock.Advance(Second);
        await rig.MapAsync("lakes");

        await rig.StepAsync(3);
        rig.Clock.Advance(Second);
        await UntilAsync(() => rig.Questions().Length == 1, "the question at 5 s");
        await rig.RestAsync();
        Assert.Empty(Rechecks(rig, "lakes"));

        rig.Inspect = (l, _) => Fits(l);
        await rig.StepAsync(4);
        rig.Clock.Advance(Second);
        await UntilAsync(() => Rechecks(rig, "lakes").Length > 0, "the check of lakes when city answers");

        Assert.Equal([10.0], Rechecks(rig, "lakes"));
        Assert.Equal([5.0, 10.0], rig.AskedAt());
    }

    /// <summary>One line for each layer that the loop takes, not one for each error.</summary>
    [Fact]
    public async Task Each_taken_layer_is_one_information_line()
    {
        await using var rig = await StartAsync();
        rig.Read = (_, _) => Throws(Stale("lakes"));
        await rig.MapAsync("lakes");
        await rig.RestAsync();
        rig.Clock.Advance(Second);
        rig.Read = (_, _) => Throws(Stale("roads"));
        await Task.WhenAll(rig.MapAsync("roads"), rig.MapAsync("roads"));

        await UntilTheRoundAt5Async(rig, "roads");
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        rig.Read = (_, _) => Throws(Stale("lakes"));
        await rig.MapAsync("lakes");
        await rig.PassUntilAsync(() => Rechecks(rig, "lakes").Length > 1, 6, "the second check of lakes");
        await rig.StepAsync(10);

        Assert.Equal(2, Rechecks(rig, "lakes").Length);
        Assert.Equal([5.0], Rechecks(rig, "roads"));
        Assert.Equal(
            [
                $"{LogLevel.Information}: {InspectedAgain("lakes")}",
                $"{LogLevel.Information}: {InspectedAgain("roads")}",
                $"{LogLevel.Information}: {InspectedAgain("lakes")}",
            ],
            Said(rig, "Layer ")
        );
    }
}
