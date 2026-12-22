using Mapvolt.Core;
using static Mapvolt.Host.Tests.LoopRig;

namespace Mapvolt.Host.Tests;

/// <summary>The rounds after the server is ready: what is asked again, how often, and what changes.</summary>
public sealed class LoopRoundTests
{
    private static Task<LayerFacts> LakesMissesColumn(LayerDefinition l) =>
        l.Name == "lakes" ? MissesColumn(l) : Fits(l);

    // Busy and not SourceUnavailable: after that one, the other layers of the source are not asked in the same round.
    private static Task<LayerFacts> CityIsSilent(LayerDefinition l) =>
        l.Source == "city" ? Fails(ErrorKind.Busy) : Fits(l);

    /// <summary>A server that started while city was down, with what its tables say from now on.</summary>
    private static async Task<LoopRig> AfterAnOutageAsync(Func<LayerDefinition, Task<LayerFacts>> answer)
    {
        var rig = new LoopRig(CityIsSilent);
        await rig.StartAsync();
        await rig.RestAsync();
        Assert.True(rig.State.IsReady, "Not ready while a source is down.");
        rig.Answer = answer;
        return rig;
    }

    [Fact]
    public async Task The_layers_of_a_source_that_returns_are_drawn_after_the_next_round()
    {
        var rig = await AfterAnOutageAsync(Fits);
        await rig.PassAsync(4);
        Assert.Equal(["parks"], rig.Drawn);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await UntilAsync(() => rig.Off.Length == 0, "all layers are drawn");

        Assert.Equal(["lakes", "parks", "roads"], rig.Drawn); // the order of the document
        Assert.Equal((1, "ready"), (rig.State.Current!.Revision, rig.State.Status));
        Assert.Equal([0], rig.AskedAt("parks")); // nobody asks again for a layer that was checked
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_that_returns_with_a_table_that_does_not_fit_costs_only_that_layer(bool dropped)
    {
        var rig = await AfterAnOutageAsync(l => dropped && l.Name == "lakes" ? Dropped(l) : LakesMissesColumn(l));
        await rig.PassAsync(5);

        Assert.Equal(["parks", "roads"], rig.Drawn);
        var lakes = Assert.Single(rig.State.Current!.Unavailable);
        Assert.Equal("It does not fit its table any more; the operator has to check it.", lakes.Reason);
        Assert.Equal(("degraded", 1), (rig.State.Status, rig.State.UnavailableLayers));
        Assert.Equal((false, 0, ""), (rig.Stopped, rig.Outcome.ExitCode, rig.Errors.ToString()));
    }

    [Fact]
    public async Task A_new_misfit_is_one_warning_with_its_cause_and_layers_that_are_back_are_one_information()
    {
        var rig = await AfterAnOutageAsync(LakesMissesColumn);
        var before = rig.Lines.Length;
        await rig.PassAsync(5);
        Assert.Equal(before + 2, rig.Lines.Length);
        Assert.Matches(@" warn .*: m\.yaml:6:\d+: .*layer lakes \(table t\.lakes\) has no column", rig.Lines[before]);
        Assert.EndsWith(": 1 layer can be drawn now: roads.", rig.Lines[before + 1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Many_layers_that_are_back_are_one_line_with_ten_names_and_the_number_of_the_others()
    {
        var rig = new LoopRig(_ => Fails(ErrorKind.Busy), Many(1_012));
        await rig.StartAsync();
        await rig.RestAsync();
        rig.Answer = l => l.Name == "l1" ? Dropped(l) : Fits(l);
        await rig.PassAsync(5);
        const string Back = ": 1,011 layers can be drawn now: l2, l3, l4, l5, l6, l7, l8, l9, l10, l11 and 1,001 more.";
        Assert.Single(rig.Lines, l => l.EndsWith(Back, StringComparison.Ordinal));
        Assert.Equal(4, rig.Lines.Length); // two of the start, and one for l1
    }

    [Fact]
    public async Task A_source_that_comes_and_goes_does_not_repeat_what_is_known_about_its_tables()
    {
        var rig = await AfterAnOutageAsync(LakesMissesColumn);
        for (var i = 0; i < 5; i++)
        {
            rig.Answer = LakesMissesColumn;
            await rig.PassAsync(60);
            rig.Answer = CityIsSilent;
            await rig.PassAsync(60);
        }
        Assert.Single(rig.Lines, l => l.Contains("lakes") && l.Contains("has no column"));

        rig.Answer = l => l.Name == "lakes" ? Dropped(l) : Fits(l); // another mistake is news
        await rig.PassAsync(60);
        Assert.Single(rig.Lines, l => l.Contains("Table t.lakes does not exist."));
    }

    /// <summary>The texts end after 100 errors, the names do not. Nothing is said twice, and nobody is left out.</summary>
    [Fact]
    public async Task Many_misfits_are_one_line_and_one_more_is_named_also_behind_the_limit_of_the_texts()
    {
        var rig = new LoopRig(_ => Fails(ErrorKind.Busy), Many(150));
        await rig.StartAsync();
        await rig.RestAsync();
        var start = rig.Lines.Length;
        rig.Answer = l => l.Name == "l150" ? Fails(ErrorKind.Busy) : Dropped(l);
        await rig.PassAsync(5);
        const string Names = "l1, l2, l3, l4, l5, l6, l7, l8, l9, l10 and 139 more.";
        Assert.EndsWith($"149 layers do not fit the database any more: {Names}", Assert.Single(rig.Lines[start..]));

        rig.Answer = Dropped;
        await rig.PassAsync(5);
        Assert.EndsWith("1 layer does not fit the database any more: l150.", Assert.Single(rig.Lines[(start + 1)..]));
        rig.Answer = l => l.Name == "l1" ? Fits(l) : Dropped(l); // now other texts are within the limit
        await rig.PassAsync(60);
        Assert.EndsWith("1 layer can be drawn now: l1.", Assert.Single(rig.Lines[(start + 2)..]));
    }

    /// <summary>Silence says nothing about the table, so the last answer counts, and Capabilities keep the box.</summary>
    [Theory]
    [InlineData(ErrorKind.SourceUnavailable)]
    [InlineData(ErrorKind.Busy)]
    public async Task A_layer_that_did_not_fit_stays_off_and_keeps_its_extent_while_its_source_is_silent(ErrorKind kind)
    {
        var rig = await AfterAnOutageAsync(LakesMissesColumn);
        await rig.PassAsync(5);
        var extent = rig.State.Current!.Unavailable[0].Extent!;
        Assert.Equal(32.339, extent.Geographic.MinX, 0.001);
        rig.Answer = _ => Fails(kind);
        await rig.PassAsync(60 + 5 + 5);
        Assert.Equal([0, 5, 65, 70, 75], rig.AskedAt("lakes")); // three rounds of silence
        var lakes = Assert.Single(rig.State.Current!.Unavailable);
        Assert.Equal("Its table in source city cannot be read at the moment.", lakes.Reason);
        Assert.Equal(extent.Geographic, lakes.Extent?.Geographic);
    }

    /// <summary>
    /// Each question costs a second, so a round of 30 s reaches a few of the 500 layers, and others each time. That is
    /// no news for a client: the Capabilities are kept as long as the snapshot is the same object.
    /// </summary>
    [Theory]
    [InlineData(ErrorKind.Busy)]
    [InlineData(ErrorKind.SourceUnavailable)]
    public async Task Rounds_that_reach_other_layers_each_time_keep_the_snapshot(ErrorKind first)
    {
        LoopRig? rig = null;
        var turn = new Lock();
        rig = new LoopRig(_ => Slow(first), Many(500));
        await rig.StartAsync();
        await rig.RestAsync();
        var snapshot = rig.State.Current;
        rig.Answer = _ => Slow(ErrorKind.Busy);
        for (var round = 1; round <= 5; round++)
        {
            var asked = rig.Asked;
            rig.Clock.Advance(TimeSpan.FromSeconds(5));
            await UntilAsync(() => rig.Asked >= asked + 30, $"round {round}");
            await rig.RestAsync();
            Assert.InRange(rig.Asked - asked, 30, 30 + 2 * 8);
            Assert.Same(snapshot, rig.State.Current);
        }

        Task<LayerFacts> Slow(ErrorKind kind)
        {
            // One at a time: the clock shows 30 s a moment before the round hears of it. Without the lock the other seven
            // could ask any number of layers in that moment, which no real clock allows.
            lock (turn)
            {
                rig!.Clock.Advance(TimeSpan.FromSeconds(1));
            }

            return Fails(kind);
        }
    }

    [Fact]
    public async Task Without_an_unavailable_layer_no_source_is_asked_again_and_a_stop_still_ends_the_loop()
    {
        var rig = await AfterAnOutageAsync(Fits);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => rig.State.Status == "ready", "all layers are drawn");
        var (asked, snapshot) = (rig.Asked, rig.State.Current);
        for (var i = 0; i < 120; i++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
        Assert.Equal(asked, rig.Asked);
        Assert.Same(snapshot, rig.State.Current);
        await rig.StopWithinASecondAsync();
    }

    /// <summary>The Capabilities are kept as long as the snapshot is the same object.</summary>
    [Fact]
    public async Task Rounds_without_news_come_every_5_s_or_for_misfits_only_every_60_s_and_change_nothing()
    {
        var rig = await AfterAnOutageAsync(l => l.Name == "lakes" ? MissesColumn(l) : CityIsSilent(l));
        await AssertNothingChangesAsync(10, 5); // roads is still silent
        rig.Answer = LakesMissesColumn;
        await AssertNothingChangesAsync(10, 60);
        Assert.Equal([.. Enumerable.Range(0, 13).Select(i => i * 5.0)], rig.AskedAt("roads"));

        async Task AssertNothingChangesAsync(int rounds, int pace)
        {
            await rig.PassAsync(5); // the round with the news
            var (asked, snapshot, lines) = (rig.AskedAt("lakes"), rig.State.Current, rig.Lines.Length);
            await rig.PassAsync(rounds * pace);
            var times = Enumerable.Range(1, rounds).Select(i => asked[^1] + i * pace);
            Assert.Equal([.. asked, .. times], rig.AskedAt("lakes"));
            Assert.Same(snapshot, rig.State.Current);
            Assert.Equal(lines, rig.Lines.Length);
        }
    }

    [Fact]
    public async Task An_unexpected_exception_after_the_start_keeps_the_snapshot_and_is_logged_once()
    {
        var rig = await AfterAnOutageAsync(_ => throw new InvalidOperationException("boom"));
        var snapshot = rig.State.Current;
        await rig.PassAsync(50);
        // The first exception ends a round, so one of the two layers may not be asked.
        Assert.Equal(11, rig.AskedAt("lakes").Union(rig.AskedAt("roads")).Count());
        Assert.Same(snapshot, rig.State.Current);
        Assert.Single(rig.Lines, l => l.Contains(" error ") && l.Contains("The server keeps its configuration."));

        rig.Answer = _ => throw new InvalidOperationException("bang");
        await rig.PassAsync(5);
        Assert.Equal(2, rig.Lines.Count(l => l.Contains(" error "))); // another text is news
        Assert.Equal((false, 0), (rig.Stopped, rig.Outcome.ExitCode));
    }
}
