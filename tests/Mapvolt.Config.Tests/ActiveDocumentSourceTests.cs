using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>An accepted document and its sources: who reads what about a failure, who is asked, and what still stops.</summary>
public sealed class ActiveDocumentSourceTests
{
    private const string Down = "Source city, layer lakes: no answer from db.internal:5432. Try again later.";
    private const string OfTables = $"{Down} 1 more layer has the same error: ponds. The server tries again by itself.";

    private static string[] Names(int count) => [.. Enumerable.Range(0, count).Select(i => $"l{i:000}")];

    // ---- the reason is for a map client, the warning for the operator ----

    [Theory]
    [InlineData(ErrorKind.SourceUnavailable, "lakes ponds", "2 layers keep what is known about their tables.")]
    [InlineData(ErrorKind.Busy, "lakes", "1 layer keeps what is known about its table. 1 layer is unavailable.")]
    [InlineData(ErrorKind.SourceUnavailable, "", "2 layers are unavailable.")]
    [InlineData(ErrorKind.Busy, "", "2 layers are unavailable.")]
    public async Task A_silent_source_gives_one_warning_that_counts_its_layers(
        ErrorKind kind,
        string known,
        string count
    )
    {
        var world = Without(kind, "city");
        var isBusy = kind == ErrorKind.Busy;
        world.Message = l => isBusy ? Down.Replace("lakes", l.Name, StringComparison.Ordinal) : Down;
        var text = Head + Layer("lakes") + Layer("ponds") + Layer("fields", "land");

        var result = await world.CompileActive(text, Known(known.Split(' ')));

        Assert.Equal(
            new ConfigurationError(3, 3, "sources.city", $"sources.city: {count} {(isBusy ? OfTables : Down)}"),
            Assert.Single(result.Warnings)
        );
        Assert.All(result.Snapshot.Unavailable, l => Assert.Equal(TableSilent, l.Reason));
    }

    [Fact]
    public async Task Known_facts_that_do_not_fit_count_as_unavailable_in_the_warning_of_the_silent_source()
    {
        var world = Without(ErrorKind.SourceUnavailable, "city");
        world.Message = _ => Down;
        var known = new Dictionary<string, LayerFacts> { ["lakes"] = OtherColumns };

        var result = await world.CompileActive(Head + Layer("lakes", body: NeedsClass), known);

        Assert.Equal($"sources.city: 1 layer is unavailable. {Down}", result.Warnings[0].Message);
    }

    [Fact]
    public async Task A_layer_that_does_not_fit_gives_the_warning_that_a_new_document_gets_as_an_error()
    {
        // Two columns that are gone, a value of another type, and a table that is gone.
        var text =
            Head
            + Layer("gone", body: "    key: [secret_key, other_key]\n")
            + Layer("good")
            + Layer("type", "land", "    filter: { lanes: many }\n")
            + Layer("dropped");
        var world = new SilentSourceWorld { Answer = l => l.Name == "dropped" ? throw Refusal(l) : Facts(RowsNow) };
        var refused = await world.Compile(text, running: null);

        var result = await world.CompileActive(text, Known("gone", "good", "type", "dropped"));

        Assert.Equal(4, refused.Errors.Length);
        Assert.Equal(refused.Errors, result.Warnings.OrderBy(w => w.Line).ThenBy(w => w.Column));
        Assert.Equal(["gone", "type", "dropped"], result.Unchecked);
        Assert.All(result.Snapshot.Unavailable, l => Assert.Equal(DoesNotFit, l.Reason));
    }

    // ---- who is asked ----

    [Fact]
    public async Task A_source_that_is_down_is_not_asked_again_and_more_than_100_other_warnings_do_not_hide_it()
    {
        // The other source is asked for all of its layers, and none of them fits.
        var names = Names(400);
        var text = Head + string.Concat(names.Select((n, i) => Layer(n, i % 2 == 0 ? "land" : "city", NeedsClass)));
        var world = Without(ErrorKind.SourceUnavailable, "city");
        world.Answer = _ => OtherColumns;
        world.Delay = _ => TimeSpan.FromMilliseconds(5);

        var result = await world.CompileActive(text, known: null);

        Assert.InRange(world.AskedOf("city").Length, 1, 8); // as many as run side by side
        Assert.Equal(200, world.AskedOf("land").Length);
        Assert.Equal(names, result.Unchecked);
        Assert.Single(result.Warnings, w => w.Path == "sources.city");
    }

    [Fact]
    public async Task Answers_from_before_the_source_went_down_count()
    {
        var names = Names(50);
        var questions = 0;
        var answered = new System.Collections.Concurrent.ConcurrentBag<string>();
        var world = new SilentSourceWorld
        {
            Silence = _ => Interlocked.Increment(ref questions) > 3 ? ErrorKind.SourceUnavailable : null,
            Answer = l =>
            {
                answered.Add(l.Name);
                return Facts(RowsNow);
            },
        };

        var result = await world.CompileActive(Head + string.Concat(names.Select(n => Layer(n))), Known(names));

        Assert.Equal(3, answered.Count);
        Assert.Equal(names.Except(answered), result.Unchecked);
        Assert.All(result.Snapshot.InOrder, l =>
            Assert.Equal(answered.Contains(l.Definition.Name) ? RowsNow : RowsBefore, l.Facts.EstimatedRows)
        );
    }

    [Fact]
    public async Task Busy_stops_no_other_layer()
    {
        var names = Names(40);
        var world = new SilentSourceWorld { Silence = l => l.Name is "l000" or "l020" ? ErrorKind.Busy : null };

        var result = await world.CompileActive(Head + string.Concat(names.Select(n => Layer(n))), Known("l000"));

        Assert.Equal(names, world.Asked);
        Assert.Equal(["l000", "l020"], result.Unchecked);
        Assert.Equal("l020", Assert.Single(result.Snapshot.Unavailable).Definition.Name);
    }

    // ---- what still stops ----

    [Theory]
    [InlineData("before the start")]
    [InlineData("while the source is slow")]
    [InlineData("reported as a dead source")] // a driver may turn the cancel into an error of the connection
    [InlineData("reported as a busy source")]
    public async Task A_cancel_reaches_the_caller_although_facts_are_known(string when)
    {
        using var cts = new CancellationTokenSource();
        var world = new SilentSourceWorld
        {
            Delay = _ =>
            {
                cts.Cancel();
                return when == "while the source is slow" ? TimeSpan.FromMinutes(10) : TimeSpan.Zero;
            },
            Silence = _ => when == "reported as a busy source" ? ErrorKind.Busy : ErrorKind.SourceUnavailable,
        };
        if (when == "before the start")
        {
            await cts.CancelAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            world.CompileActive(Head + Layer("lakes"), Known("lakes"), ct: cts.Token)
        );

        Assert.Equal(when == "before the start" ? [] : ["lakes"], world.Asked);
    }

    [Fact]
    public async Task An_unexpected_exception_comes_through_although_facts_are_known()
    {
        var world = Without(ErrorKind.Busy, "city");
        world.Answer = _ => throw new InvalidOperationException("a bug");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            world.CompileActive(Head + Layer("lakes") + Layer("fields", "land"), Known("lakes", "fields"))
        );

        Assert.Equal("a bug", thrown.Message);
    }
}
