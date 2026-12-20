using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.LoopRig;
using static Mapvolt.Host.Tests.SilentRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Cases around refused sources that the first tests did not describe: questions that end without an answer and
/// without a failure, several sources at once, a table that changed during the outage, and what an answer costs
/// on the map path. The first round of every test ends at 0 s on the clock.
/// </summary>
public sealed class RefusalEdgeTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static string DoesNotAnswer(string source) =>
        $"Source {source} does not answer. Its maps are refused, and it is asked again every 5 s.";

    private static string DrawnAgain(string source) => $"Maps of source {source} are drawn again.";

    private static int Said(SilentRig rig, LogLevel level, string text) =>
        rig.Log.Lines.Count(l => l.Level == level && l.Text == text);

    /// <summary>
    /// A full pool or a limit of the server says nothing about the database: such a question neither refuses the
    /// source nor ends its doubt, and the source is asked again 5 s later, not sooner and not more often.
    /// </summary>
    [Theory]
    [InlineData(ErrorKind.Busy)]
    [InlineData(ErrorKind.LimitReached)]
    public async Task A_question_that_ends_without_an_SQLSTATE_and_not_unavailable_refuses_nothing_and_comes_again_in_5_s(
        ErrorKind kind
    )
    {
        await using var rig = await StartAsync();
        rig.Inspect = (_, _) => Fails(new MapvoltException(kind, "All connections of source city are in use."));
        rig.Read = (_, _) => Throws(Silent());
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await rig.MapAsync("lakes");
        await UntilAsync(() => rig.Questions().Length == 1, "the first question");
        await rig.RestAsync();

        for (var t = 6; t <= 30; t++)
        {
            rig.Clock.Advance(Second);
            await SettleAsync();
            Assert.False(rig.State.IsRefused("city"), $"Refused at {t} s.");
        }

        Assert.Equal([5.0, 10.0, 15.0, 20.0, 25.0, 30.0], rig.AskedAt());
        Assert.Equal(0, Said(rig, LogLevel.Warning, DoesNotAnswer("city")));
        rig.Read = (_, _) => Answers();
        Assert.Null(await rig.MapAsync("roads")); // still read, not refused
    }

    /// <summary>
    /// A failed read of each source at 1 s, so that both are doubtful when the loop wakes for its round at 5 s, and
    /// both get their question in that round.
    /// </summary>
    private static async Task BothDoubtfulAt5Async(SilentRig rig)
    {
        rig.Read = (_, _) => Throws(Silent());
        rig.Clock.Advance(Second);
        await Task.WhenAll(rig.MapAsync("lakes"), rig.MapAsync("parks"));
        await rig.RestAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(4));
    }

    /// <summary>
    /// Two sources go quiet together, and their questions reach their limit on the same tick. Each gets one warning and,
    /// when it returns, one line and a check of all its layers.
    /// </summary>
    [Fact]
    public async Task Two_sources_whose_questions_fail_together_get_one_warning_each_and_all_their_layers_checked_on_return()
    {
        await using var rig = await StartAsync();
        rig.Inspect = UntilCancelled;
        await BothDoubtfulAt5Async(rig);
        await UntilAsync(
            () => rig.Clock.Waits.Count(w => w == TimeSpan.FromSeconds(15)) == 2,
            "both questions wait on their limit"
        );
        Assert.Equal([5.0], rig.AskedAt("city"));
        Assert.Equal([5.0], rig.AskedAt("land"));
        rig.Inspect = (_, _) => Fails(Silent());
        rig.Clock.Advance(TimeSpan.FromSeconds(15)); // both limits end on this tick
        await UntilAsync(
            () => rig.State.IsRefused("city") && rig.State.IsRefused("land"),
            "the refusal of both sources"
        );
        await rig.RestAsync();

        rig.Inspect = (l, _) => l.Source == "city" ? Fits(l) : Fails(Silent());
        await rig.PassUntilAsync(() => !rig.State.IsRefused("city"), 10, "the return of city");
        await rig.StepAsync(10);
        Assert.True(rig.State.IsRefused("land"));

        rig.Inspect = (l, _) => Fits(l);
        await rig.PassUntilAsync(() => !rig.State.IsRefused("land"), 10, "the return of land");
        await rig.StepAsync(10);

        foreach (var source in (string[])["city", "land"])
        {
            Assert.Equal(1, Said(rig, LogLevel.Warning, DoesNotAnswer(source)));
            Assert.Equal(1, Said(rig, LogLevel.Information, DrawnAgain(source)));
        }
        Assert.Equal(2, rig.Log.Lines.Count(l => l.Level >= LogLevel.Warning));
        Assert.Equal("ready", rig.State.Status);
        Assert.Equal(
            ["lakes", "parks", "roads"],
            rig.Inspections.Where(i => !i.IsQuestion && i.At > 20).Select(i => i.Layer).Order(StringComparer.Ordinal)
        );
    }

    /// <summary>
    /// Something that no source should throw is a bug of ours. It does not keep another source from its return and the
    /// check of its layers in the same round, it is one error line, and its own source stays as it was.
    /// </summary>
    [Fact]
    public async Task An_unexpected_exception_from_one_question_does_not_stop_the_return_of_another_source()
    {
        await using var rig = await StartAsync();
        rig.Inspect = (_, _) => Fails(Silent());
        await BothDoubtfulAt5Async(rig);
        await UntilAsync(
            () => rig.State.IsRefused("city") && rig.State.IsRefused("land"),
            "the refusal of both sources"
        );
        await rig.RestAsync();

        var bug = new InvalidOperationException("A bug behind the source land.");
        rig.Inspect = (l, _) => l.Source == "land" ? Fails(bug) : Fits(l);
        rig.Read = (_, _) => Answers();
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(
            () => rig.Inspections.Count(i => i.Source == "city" && !i.IsQuestion && i.At == 10) == 2,
            "the check of lakes and roads in the round of the exception"
        );
        await rig.RestAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(5)); // the next round meets the same exception
        await UntilAsync(() => rig.Questions("land").Length == 3, "the next question to land");
        await rig.RestAsync();

        Assert.Equal(1, Said(rig, LogLevel.Information, DrawnAgain("city")));
        Assert.False(rig.State.IsRefused("city"));
        Assert.True(rig.State.IsRefused("land"));
        Assert.Equal([5.0, 10.0, 15.0], rig.AskedAt("land"));
        var error = Assert.Single(rig.Log.Lines, l => l.Level >= LogLevel.Error);
        Assert.Same(bug, error.Error);
        Assert.Equal(1, Said(rig, LogLevel.Warning, DoesNotAnswer("land")));
        Assert.Null(await rig.MapAsync("lakes"));
    }

    /// <summary>
    /// A full pool waits for a free connection up to the deadline, then says Busy without an SQLSTATE. A question that
    /// waits like that is no silence, also when the deadline is long.
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(60)]
    public async Task A_question_that_waits_for_a_full_pool_until_the_deadline_never_refuses_the_source(int deadline)
    {
        var document = Document.Replace(
            "version: 1\n",
            $"version: 1\nlimits: {{ deadline: {deadline}s }}\n",
            StringComparison.Ordinal
        );
        await using var rig = await StartAsync(document, patience: TimeSpan.FromSeconds(5));
        rig.Inspect = async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(deadline), rig.Clock, ct);
            throw new MapvoltException(
                ErrorKind.Busy,
                "The server is busy: all connections to source city are in use."
            );
        };
        rig.Read = (_, ct) => Hangs(ct); // a map that waits for a place in the pool
        Assert.IsAssignableFrom<OperationCanceledException>(await rig.LeftAfterAsync("lakes", 6)); // a doubt
        await UntilAsync(() => rig.Questions().Length == 1, "the question");
        Assert.Equal([6.0], rig.AskedAt());

        for (var t = 7; t <= deadline + 15; t++)
        {
            rig.Clock.Advance(Second);
            await SettleAsync();
            Assert.False(rig.State.IsRefused("city"), $"Refused at {t} s with a deadline of {deadline} s.");
        }

        Assert.True(rig.Questions().Length >= 2, "The source was not asked again after its pool was full.");
        Assert.Equal(0, Said(rig, LogLevel.Warning, DoesNotAnswer("city")));
    }

    /// <summary>
    /// The layers of a refused source are read again when it returns, because its tables may have changed during the
    /// outage. A table that still fits but now has another extent, another CRS and one more column must be drawn and
    /// described with what it is now. The PostGIS source keeps what each inspection found about the table and builds its
    /// SQL from that, so old facts beside a new table give SQL that mixes the two: with another SRID the box of a map is
    /// in the old CRS and the envelope carries the new SRID, and the map comes back empty and complete.
    /// </summary>
    [Fact]
    public async Task A_table_that_changed_during_the_outage_is_served_with_its_new_facts_after_the_return()
    {
        await using var rig = await StartAsync();
        var before = rig.State.Current!.Layers["lakes"].Facts;
        rig.Inspect = (_, _) => Fails(Silent());
        rig.Read = (_, _) => Throws(Silent());
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await rig.MapAsync("lakes");
        await UntilAsync(() => rig.State.IsRefused("city"), "the refusal");
        await rig.RestAsync();

        var after = before with
        {
            Crs = new ClosedFormProjection().Resolve("EPSG:4326"),
            Extent = new Box(32.4, 39.8, 33.1, 40.1),
            Columns = [.. before.Columns, new AttributeColumn("depth", AttributeType.Double)],
        };
        rig.Inspect = (l, _) => l.Name == "lakes" ? Task.FromResult(after) : Fits(l);
        await rig.PassUntilAsync(
            () =>
                !rig.State.IsRefused("city")
                && rig.Inspections.Any(i => i.Layer == "lakes" && !i.IsQuestion && i.At > 0),
            10,
            "the return and the check of lakes"
        );
        await rig.StepAsync(5);

        var now = rig.State.Current!.Layers["lakes"].Facts;
        Assert.True(
            (now.Crs.Id, now.Extent, now.Columns.Length) == (after.Crs.Id, after.Extent, after.Columns.Length),
            $"lakes is served with the facts from before the outage: CRS {now.Crs.Id}, extent {now.Extent}, "
                + $"{now.Columns.Length} columns. The table has CRS {after.Crs.Id}, extent {after.Extent}, "
                + $"{after.Columns.Length} columns."
        );
    }

    /// <summary>
    /// Every chunk of every map tells the state that its source answered. While all sources work this allocates
    /// nothing; while another source is refused it allocates nothing either, after the first answer.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Telling_the_state_that_a_source_answered_allocates_nothing(bool anotherIsRefused)
    {
        var state = new ServerState();
        if (anotherIsRefused)
        {
            state.SourceSilent("land");
            Assert.True(state.Refuse("land"));
        }
        var city = "city";
        for (var i = 0; i < 30_000; i++)
        {
            state.SourceWorked(city);
            state.SourceAnswered(city);
        }

        var least = long.MaxValue;
        for (var round = 0; round < 7; round++)
        {
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++)
            {
                state.SourceWorked(city);
                state.SourceAnswered(city);
            }
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - bytes);
        }

        Assert.True(least == 0, $"10,000 answers allocated {least:N0} bytes in the best of 7 rounds.");
        Assert.Equal(anotherIsRefused, state.IsRefused("land"));
    }
}
