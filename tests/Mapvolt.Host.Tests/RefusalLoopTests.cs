using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.LoopRig;
using static Mapvolt.Host.Tests.SilentRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The loop asks a source that raised a doubt one question; if that fails too, the maps of the source are refused at
/// once and the source is asked every 5 s, until the first answer ends the refusal. The first round of every test ends
/// at 0 s on the clock.
/// </summary>
public sealed class RefusalLoopTests
{
    private const string DoesNotAnswer =
        "Source city does not answer. Its maps are refused, and it is asked again every 5 s.";

    private const string DrawnAgain = "Maps of source city are drawn again.";

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static Task<LayerFacts> CitySilent(LayerDefinition l, CancellationToken _) =>
        l.Source == "city" ? Fails(Silent()) : Fits(l);

    private static string WithDeadline(int seconds) =>
        Document.Replace("version: 1\n", $"version: 1\nlimits: {{ deadline: {seconds}s }}\n", StringComparison.Ordinal);

    private static (LogLevel Level, string Category, string Text, Exception? Error)[] Said(
        SilentRig rig,
        string text
    ) => [.. rig.Log.Lines.Where(l => l.Text == text)];

    private static Task UntilAskedAsync(SilentRig rig, int questions) =>
        UntilAsync(() => rig.Questions().Length >= questions, $"question {questions}");

    /// <summary>A map of lakes is refused at once and does not reach the source.</summary>
    private static async Task AssertRefusedAsync(SilentRig rig)
    {
        var reads = rig.ReadsOf("city");
        var error = await rig.MapAsync("lakes")
            .WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.True(
            error is MapvoltException { Kind: ErrorKind.SourceUnavailable, InnerException: null },
            $"Not refused: {error}"
        );
        Assert.Equal(reads, rig.ReadsOf("city"));
    }

    /// <summary>At 5 s a read finds no answer, and the question at once finds none either.</summary>
    private static async Task<SilentRig> RefusedAt5Async(string document = Document)
    {
        var rig = await StartAsync(document);
        rig.Inspect = CitySilent;
        rig.Read = (_, _) => Throws(Silent());
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await rig.MapAsync("lakes");
        await UntilAsync(() => rig.State.IsRefused("city"), "the refusal");
        Assert.Equal([5.0], rig.AskedAt());
        await rig.RestAsync();
        return rig;
    }

    /// <summary>
    /// The driver says nothing when packets are swallowed: a map only ends at its deadline, cancelled. That alone is a
    /// doubt. The question comes 5 s after the last round and fails at its limit, deadline + 5 s.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Packets_swallowed_while_running_refuse_the_source_without_SourceUnavailable_from_a_map(
        bool questionIgnoresItsToken
    )
    {
        await using var rig = await StartAsync(WithDeadline(2));
        rig.Read = (_, ct) => Hangs(ct);
        rig.Inspect = questionIgnoresItsToken ? IgnoresToken : UntilCancelled;

        Assert.IsAssignableFrom<OperationCanceledException>(await rig.LeftAfterAsync("lakes", 2));
        await rig.RestAsync();
        await rig.StepAsync(2);
        Assert.Empty(rig.Questions()); // not within 5 s after the first round
        rig.Clock.Advance(Second);
        await UntilAskedAsync(rig, 1);
        Assert.Equal([5.0], rig.AskedAt());
        Assert.Contains(rig.Questions()[0].Layer, (string[])["lakes", "roads"]);
        await rig.UntilQuestionWaitsAsync(TimeSpan.FromSeconds(7));

        for (var t = 6; t < 12; t++)
        {
            rig.Clock.Advance(Second);
            await SettleAsync();
            Assert.False(rig.State.IsRefused("city"), $"Refused at {t} s, before the question reached its limit.");
        }
        rig.Clock.Advance(Second);
        await UntilAsync(() => rig.State.IsRefused("city"), "the refusal at 12 s");

        await AssertRefusedAsync(rig);
        var warning = Assert.Single(Said(rig, DoesNotAnswer));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.NotNull(warning.Error);
    }

    [Theory]
    [InlineData(10, 15)]
    [InlineData(60, 65)]
    public async Task A_question_fails_when_it_reaches_the_deadline_and_5_s(int deadline, int limit)
    {
        await using var rig = await StartAsync(WithDeadline(deadline));
        rig.Inspect = IgnoresToken;
        rig.Read = (_, _) => Throws(Silent());
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await rig.MapAsync("lakes");
        await UntilAskedAsync(rig, 1);
        await rig.UntilQuestionWaitsAsync(TimeSpan.FromSeconds(limit));

        await rig.StepAsync(limit - 1);
        Assert.False(rig.State.IsRefused("city"), "Refused before the question reached its limit.");
        rig.Clock.Advance(Second);
        await UntilAsync(() => rig.State.IsRefused("city"), $"the refusal {limit} s after the question");
    }

    [Fact]
    public async Task A_thousand_doubts_in_one_second_bring_one_question_and_the_next_comes_5_s_after_that_round()
    {
        await using var rig = await StartAsync();
        rig.Read = (_, _) => Throws(Silent());
        rig.Clock.Advance(TimeSpan.FromSeconds(10));

        await ThousandDoubtsAsync();
        await UntilAskedAsync(rig, 1);
        await SettleAsync();
        Assert.Equal([10.0], rig.AskedAt());

        rig.Clock.Advance(Second);
        await ThousandDoubtsAsync(); // at 11 s, after the round of 10 s
        await rig.RestAsync();
        for (var t = 12; t < 15; t++)
        {
            rig.Clock.Advance(Second);
            await SettleAsync();
            Assert.True(rig.AskedAt() is [10.0], $"Asked again at {t} s: {string.Join(", ", rig.AskedAt())}.");
        }
        rig.Clock.Advance(Second);
        await UntilAskedAsync(rig, 2);
        await SettleAsync();
        Assert.Equal([10.0, 15.0], rig.AskedAt());
        Assert.False(rig.State.IsRefused("city")); // every question was answered

        Task ThousandDoubtsAsync() => Task.WhenAll(Enumerable.Range(0, 1_000).Select(_ => rig.MapAsync("lakes")));
    }

    [Fact]
    public async Task While_refused_the_source_gets_one_question_every_5_s_about_one_of_its_layers_and_one_warning()
    {
        await using var rig = await RefusedAt5Async();

        for (var question = 2; question <= 11; question++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(5));
            await UntilAskedAsync(rig, question);
            await rig.RestAsync();
        }
        await SettleAsync();

        Assert.Equal([.. Enumerable.Range(1, 11).Select(i => i * 5.0)], rig.AskedAt());
        Assert.All(rig.Questions(), q => Assert.Contains(q.Layer, (string[])["lakes", "roads"]));
        Assert.Empty(rig.Questions("land"));
        // While a source is refused it is asked, not its tables one by one.
        Assert.DoesNotContain(rig.Inspections, i => i.Source == "city" && !i.IsQuestion && i.At > 0);
        await AssertRefusedAsync(rig);
        var warning = Assert.Single(Said(rig, DoesNotAnswer));
        Assert.Equal((LogLevel.Warning, true), (warning.Level, warning.Error is not null));
    }

    [Fact]
    public async Task An_answered_question_ends_the_refusal_and_then_all_layers_of_the_source_are_checked()
    {
        await using var rig = await RefusedAt5Async();
        rig.Inspect = (l, _) => Fits(l);
        rig.Read = (_, _) => Answers();

        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => !rig.State.IsRefused("city"), "the end of the refusal");
        await UntilAsync(
            () => rig.Inspections.Count(i => i.Source == "city" && !i.IsQuestion && i.At == 10) == 2,
            "the check of lakes and roads"
        );

        Assert.Equal([5.0, 10.0], rig.AskedAt());
        Assert.Equal(
            ["lakes", "roads"],
            rig.Inspections.Where(i => i.Source == "city" && !i.IsQuestion && i.At == 10).Select(i => i.Layer).Order()
        );
        Assert.Null(await rig.MapAsync("lakes"));
        await UntilAsync(() => Said(rig, DrawnAgain).Length > 0, "the line that maps are drawn again");
        Assert.Equal(LogLevel.Information, Assert.Single(Said(rig, DrawnAgain)).Level);
        Assert.Equal((1, "ready"), (rig.State.Current!.Revision, rig.State.Status));

        // A second outage is a second warning.
        rig.Inspect = CitySilent;
        rig.Read = (_, _) => Throws(Silent());
        await rig.MapAsync("roads");
        await rig.PassUntilAsync(() => rig.State.IsRefused("city"), 30, "the second refusal");
        Assert.Equal(2, Said(rig, DoesNotAnswer).Length);
    }

    [Fact]
    public async Task A_source_down_at_the_start_gets_one_question_a_round_and_its_layers_return_together()
    {
        await using var rig = await StartAsync(inspect: CitySilent);
        Assert.Equal(["lakes", "roads"], rig.State.Current!.Unavailable.Select(l => l.Definition.Name));
        await rig.RestAsync();

        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => rig.State.IsRefused("city"), "the refusal");
        await rig.RestAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAskedAsync(rig, 2);
        await rig.RestAsync();
        rig.Inspect = (l, _) => Fits(l);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => rig.State.Current!.Unavailable.IsEmpty, "lakes and roads are drawn");

        Assert.Equal([5.0, 10.0, 15.0], rig.AskedAt());
        Assert.DoesNotContain(rig.Inspections, i => i.Source == "city" && !i.IsQuestion && i.At is > 0 and < 15);
        Assert.False(rig.State.IsRefused("city"));
        await UntilAsync(() => Said(rig, DrawnAgain).Length == 1, "the line that maps are drawn again");
        await UntilAsync(
            () => Said(rig, "2 layers can be drawn now: lakes, roads.").Length == 1,
            "the line of the layers"
        );
    }

    /// <summary>
    /// One failed read at 1 s raises a doubt, and the question at 5 s answers as <paramref name="answer"/> says. Until
    /// then nothing is refused. Returns the layer that the question asked about.
    /// </summary>
    private static async Task<string> AnsweredAt5Async(
        SilentRig rig,
        Func<LayerDefinition, CancellationToken, Task<LayerFacts>> answer
    )
    {
        rig.Clock.Advance(Second);
        rig.Read = (_, _) => Throws(Silent());
        await rig.MapAsync("lakes");
        rig.Inspect = answer;
        rig.Read = (_, _) => Answers();
        await rig.RestAsync(); // until 5 s after the first round

        for (var t = 2; t < 5; t++)
        {
            rig.Clock.Advance(Second);
            await SettleAsync();
            Assert.False(rig.State.IsRefused("city"), $"Refused at {t} s after one failed read.");
        }
        rig.Clock.Advance(Second);
        await UntilAskedAsync(rig, 1);
        return rig.Questions()[0].Layer;
    }

    private static string[] CheckedAfterTheStart(SilentRig rig) =>
        [.. rig.Inspections.Where(i => i.Source == "city" && !i.IsQuestion && i.At > 0).Select(i => i.Layer)];

    /// <summary>
    /// The question passes an extent, so a different extent says nothing, and neither do a row estimate or warnings.
    /// The layer is not checked again, and Capabilities are kept.
    /// </summary>
    [Fact]
    public async Task A_question_that_answers_with_the_same_facts_changes_no_layer()
    {
        await using var rig = await StartAsync();
        var snapshot = rig.State.Current;
        await AnsweredAt5Async(rig, async (l, _) =>
            (await Fits(l)) with
            {
                Extent = new Box(0, 0, 1, 1),
                EstimatedRows = 7,
                Warnings = ["No spatial index on \"t\".\"lakes\"."],
            }
        );
        await SettleAsync();

        Assert.False(rig.State.IsRefused("city"));
        Assert.Same(snapshot, rig.State.Current);
        Assert.DoesNotContain(rig.Log.Lines, l => l.Level >= LogLevel.Warning);
        Assert.Empty(CheckedAfterTheStart(rig));
        Assert.Null(await rig.MapAsync("lakes"));
    }

    [Fact]
    public async Task A_question_that_answers_with_other_facts_checks_that_layer_in_the_same_round()
    {
        await using var rig = await StartAsync();
        var snapshot = rig.State.Current;
        var asked = await AnsweredAt5Async(rig, (l, _) => MissesColumn(l));
        await UntilAsync(
            () => rig.State.Current!.Unavailable.Any(l => l.Definition.Name == asked),
            $"{asked} is switched off in the round of the question"
        );
        await SettleAsync();

        Assert.False(rig.State.IsRefused("city"));
        Assert.DoesNotContain(rig.Log.Lines, l => l.Text.Contains("does not answer", StringComparison.Ordinal));
        var current = rig.State.Current!;
        Assert.NotSame(snapshot, current);
        Assert.Equal(1, current.Revision);
        var off = Assert.Single(current.Unavailable);
        Assert.Equal("It does not fit its table any more; the operator has to check it.", off.Reason);
        Assert.Equal([asked], CheckedAfterTheStart(rig));
        Assert.Equal(
            [5.0],
            rig.Inspections.Where(i => i.Layer == asked && !i.IsQuestion && i.At > 0).Select(i => i.At)
        );
        var warning = Assert.Single(rig.Log.Lines, l => l.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Warning, warning.Level);
        var line = asked == "lakes" ? 6 : 8;
        Assert.Matches($@"m\.yaml:{line}:\d+: .*layer {asked} \(table t\.{asked}\) has no column", warning.Text);
        // A map of a layer that is off is refused with the reason above, before any source is read.
        Assert.False(current.Layers.ContainsKey(asked));
        Assert.Null(await rig.MapAsync(asked == "lakes" ? "roads" : "lakes"));
    }

    [Fact]
    public async Task A_question_that_answers_with_a_new_CRS_swaps_the_snapshot_and_maps_use_the_new_CRS()
    {
        await using var rig = await StartAsync();
        var snapshot = rig.State.Current;
        var wgs84 = new ClosedFormProjection().Resolve("EPSG:4326");
        var asked = await AnsweredAt5Async(rig, async (l, _) =>
            (await Fits(l)) with
            {
                Crs = wgs84,
                Extent = new Box(32.4, 39.8, 33.1, 40.1),
            }
        );
        await UntilAsync(() => !ReferenceEquals(snapshot, rig.State.Current), "a new snapshot");
        await SettleAsync();

        var current = rig.State.Current!;
        Assert.Equal((1L, "EPSG:4326"), (current.Revision, current.Layers[asked].Facts.Crs.Id));
        Assert.Equal("EPSG:3857", current.Layers[asked == "lakes" ? "roads" : "lakes"].Facts.Crs.Id);
        Assert.Equal([asked], CheckedAfterTheStart(rig));
        Assert.DoesNotContain(rig.Log.Lines, l => l.Level >= LogLevel.Warning);
        Assert.Null(await rig.MapAsync(asked)); // it reads the layer of the new snapshot
    }

    /// <summary>
    /// All layers of a source that returns are checked. A new row estimate or new warnings are no news, so Capabilities
    /// are kept. A new extent of a drawn layer is news.
    /// </summary>
    [Theory]
    [InlineData("row estimate", false)]
    [InlineData("warnings", false)]
    [InlineData("extent", true)]
    public async Task After_a_return_only_facts_that_Capabilities_show_swap_the_snapshot(string change, bool swaps)
    {
        await using var rig = await RefusedAt5Async();
        var snapshot = rig.State.Current;
        var box = new Box(3600000, 4800000, 3700000, 4900000);
        rig.Inspect = async (l, _) =>
            change switch
            {
                "row estimate" => (await Fits(l)) with { EstimatedRows = 99 },
                "warnings" => (await Fits(l)) with { Warnings = ["No spatial index on \"t\".\"lakes\"."] },
                _ => (await Fits(l)) with { Extent = box },
            };
        rig.Read = (_, _) => Answers();
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => CheckedAfterTheStart(rig).Length == 2, "the check of lakes and roads");
        await SettleAsync();
        const string Said = "No spatial index on \"t\".\"lakes\".";
        var lines = change == "warnings" ? 2 : 0; // one for lakes and one for roads, which answer alike
        await UntilAsync(() => rig.Log.Lines.Count(l => l.Text.EndsWith(Said)) == lines, "the warnings in the log");

        Assert.False(rig.State.IsRefused("city"));
        Assert.Equal(swaps, !ReferenceEquals(snapshot, rig.State.Current));
        Assert.Equal(1, rig.State.Current!.Revision);
        if (swaps)
        {
            Assert.Equal(box, rig.State.Current.Layers["lakes"].Facts.Extent);
        }
    }

    [Theory]
    [InlineData(ErrorKind.Busy, null)]
    [InlineData(ErrorKind.Busy, "57014")]
    [InlineData(ErrorKind.SourceUnavailable, "42P01")]
    public async Task Reads_that_end_busy_or_with_an_SQLSTATE_are_never_refused_and_bring_no_question(
        ErrorKind kind,
        string? state
    )
    {
        await using var rig = await StartAsync();
        rig.Inspect = CitySilent; // a question would fail
        rig.Read = (_, _) =>
            Throws(state is null ? new MapvoltException(kind, "The server is busy.") : Answered(kind, state));

        for (var t = 1; t <= 20; t++)
        {
            rig.Clock.Advance(Second);
            await rig.MapAsync("lakes");
            await rig.MapAsync("roads");
            await SettleAsync();
            Assert.False(rig.State.IsRefused("city"), $"Refused at {t} s.");
        }

        Assert.Empty(rig.Questions());
    }

    [Fact]
    public async Task A_thousand_clients_that_leave_after_100_ms_bring_no_question()
    {
        await using var rig = await StartAsync(WithDeadline(2));
        rig.Read = (_, ct) => Hangs(ct);
        for (var i = 0; i < 1_000; i++)
        {
            await rig.LeftAfterAsync("lakes", 0.1);
        }
        await SettleAsync();
        Assert.Empty(rig.Questions());

        rig.Read = (_, _) => Throws(Silent()); // a real doubt, at 100 s
        await rig.MapAsync("lakes");
        await UntilAskedAsync(rig, 1);

        Assert.Equal([100.0], rig.AskedAt().Select(t => Math.Round(t, 3)));
    }

    [Fact]
    public async Task A_map_answered_while_the_question_runs_wins_over_the_failed_question()
    {
        await using var rig = await StartAsync();
        var question = new TaskCompletionSource<LayerFacts>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Inspect = (_, _) => question.Task;
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        rig.Read = (_, _) => Throws(Silent());
        await rig.MapAsync("lakes");
        await UntilAskedAsync(rig, 1);

        rig.Read = (_, _) => Answers();
        Assert.Null(await rig.MapAsync("roads"));
        question.SetException(Silent());
        await SettleAsync();

        Assert.False(rig.State.IsRefused("city"));
        Assert.Null(await rig.MapAsync("lakes"));
        Assert.Empty(Said(rig, DoesNotAnswer));
    }

    /// <summary>A statement timeout reaches the question as an answer, because its limit is longer than the deadline.</summary>
    [Theory]
    [InlineData(ErrorKind.Busy, "57014")]
    [InlineData(ErrorKind.SourceUnavailable, "42P01")]
    [InlineData(ErrorKind.InvalidParameter, null)]
    public async Task A_question_that_ends_with_an_error_of_the_database_is_an_answer(ErrorKind kind, string? state)
    {
        await using var rig = await StartAsync();
        rig.Inspect = (_, _) =>
            Fails(state is null ? new MapvoltException(kind, "Table t.lakes does not exist.") : Answered(kind, state));
        rig.Read = (_, _) => Throws(Silent());
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await rig.MapAsync("lakes");
        await UntilAskedAsync(rig, 1);
        await SettleAsync();

        Assert.False(rig.State.IsRefused("city"));
        Assert.Empty(Said(rig, DoesNotAnswer));
    }

    [Fact]
    public async Task A_stop_while_a_question_hangs_ends_within_a_second()
    {
        var rig = await StartAsync();
        rig.Inspect = IgnoresToken;
        rig.Read = (_, _) => Throws(Silent());
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await rig.MapAsync("lakes");
        await UntilAskedAsync(rig, 1);

        await rig.StopWithinASecondAsync();
    }
}
