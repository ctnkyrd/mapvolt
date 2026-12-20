using Mapvolt.Core;
using static Mapvolt.Host.Tests.SilentRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What <see cref="ObservedSources"/> makes of each read and inspection: a doubt, an answer, or neither; and the refusal
/// of a map of a refused source, before the read begins. No loop runs here: a doubt is seen by
/// <see cref="RefusalMembers.UntilDoubtAsync"/>, an answer by a failed question that no longer refuses.
/// </summary>
public sealed class SourceDoubtTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Refusal =
        "Layer lakes cannot be drawn now, so no map was drawn. Source city cannot be read at the moment. "
        + "Try again later, or ask without this layer.";

    private static async Task<SilentRig> RefusedAsync()
    {
        var rig = await ActiveAsync();
        rig.State.SourceSilent("city");
        Assert.True(rig.State.Refuse("city"));
        return rig;
    }

    [Fact]
    public async Task A_map_of_a_refused_source_ends_at_once_with_the_text_and_the_read_never_begins()
    {
        await using var rig = await RefusedAsync();
        rig.Read = (_, ct) => Hangs(ct);

        var error = await rig.MapAsync(["lakes", "roads"], Ct).WaitAsync(TimeSpan.FromSeconds(1), Ct);

        var refused = Assert.IsType<MapvoltException>(error);
        Assert.Equal((ErrorKind.SourceUnavailable, Refusal), (refused.Kind, refused.Message));
        Assert.Null(refused.InnerException); // nothing for the log, so no line per tile
        Assert.Equal(0, rig.ReadsOf("city"));
    }

    [Fact]
    public async Task The_refusal_names_the_first_layer_of_the_read()
    {
        await using var rig = await RefusedAsync();

        var error = await rig.MapAsync(["roads", "lakes"], Ct);

        Assert.Equal(Refusal.Replace("lakes", "roads", StringComparison.Ordinal), error?.Message);
    }

    [Fact]
    public async Task While_one_source_is_refused_the_maps_of_another_are_read()
    {
        await using var rig = await RefusedAsync();
        rig.Read = (_, _) => Answers();

        Assert.Null(await rig.MapAsync("parks"));
        Assert.Equal(1, rig.ReadsOf("land"));
    }

    /// <summary>A question is an inspection; it must reach the source, or nothing could end the refusal.</summary>
    [Fact]
    public async Task An_inspection_of_a_refused_source_still_reaches_it()
    {
        await using var rig = await RefusedAsync();
        var lakes = rig.State.Current!.Layers["lakes"].Definition;

        await rig.Observed.Get("city").InspectAsync(lakes, Ct);

        Assert.Single(rig.Inspections);
    }

    public static TheoryData<string> Doubts => ["read without a state", "read with a driver error", "inspection"];

    [Theory]
    [MemberData(nameof(Doubts))]
    public async Task No_answer_without_an_SQLSTATE_is_a_doubt_and_the_error_goes_on_unchanged(string how)
    {
        await using var rig = await ActiveAsync();
        var woke = rig.State.UntilDoubtAsync(Ct);
        MapvoltException error = how switch
        {
            "read without a state" => new(ErrorKind.SourceUnavailable, NoAnswer),
            "read with a driver error" => new(ErrorKind.SourceUnavailable, NoAnswer, new Sql(null)),
            _ => Silent(),
        };
        rig.Read = (_, _) => Throws(error);
        rig.Inspect = (_, _) => Fails(error);

        var seen =
            how == "inspection"
                ? await Record.ExceptionAsync(async () =>
                    await rig.Observed.Get("city").InspectAsync(rig.State.Current!.Layers["lakes"].Definition, Ct)
                )
                : await rig.MapAsync("lakes");

        Assert.Same(error, seen);
        await woke.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(rig.State.IsRefused("city")); // a doubt, never a refusal by itself
    }

    /// <summary>The database answered with an error (SQLSTATE), or the pool was full (neither): no doubt.</summary>
    [Theory]
    [InlineData(ErrorKind.Busy, null)] // all connections in use
    [InlineData(ErrorKind.Busy, "57014")] // statement timeout
    [InlineData(ErrorKind.SourceUnavailable, "42P01")] // the table is gone
    [InlineData(ErrorKind.SourceUnavailable, "28P01")] // wrong password
    [InlineData(ErrorKind.SourceUnavailable, "57P03")] // starting up
    [InlineData(ErrorKind.LimitReached, "54000")]
    [InlineData(ErrorKind.LimitReached, null)]
    [InlineData(ErrorKind.InvalidParameter, null)]
    public async Task Errors_with_an_SQLSTATE_and_a_full_pool_raise_no_doubt(ErrorKind kind, string? state)
    {
        await using var rig = await ActiveAsync();
        var woke = rig.State.UntilDoubtAsync(Ct);
        var error = state is null ? new MapvoltException(kind, "The server is busy.") : Answered(kind, state);
        rig.Read = (_, _) => Throws(error);
        rig.Inspect = (_, _) => Fails(error);

        Assert.Same(error, await rig.MapAsync("lakes"));
        await Assert.ThrowsAsync<MapvoltException>(async () =>
            await rig.Observed.Get("city").InspectAsync(rig.State.Current!.Layers["roads"].Definition, Ct)
        );
        Assert.False(woke.IsCompleted, $"{kind} with SQLSTATE {state ?? "none"} was taken for a doubt.");

        rig.Read = (_, _) => Throws(Silent());
        await rig.MapAsync("lakes");
        await woke.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    /// <summary>A client that leaves early is no event, a thousand times over.</summary>
    [Fact]
    public async Task A_client_that_leaves_after_100_ms_raises_no_doubt()
    {
        await using var rig = await ActiveAsync(TimeSpan.FromSeconds(1));
        rig.Read = (_, ct) => Hangs(ct);
        var woke = rig.State.UntilDoubtAsync(Ct);

        for (var i = 0; i < 1_000; i++)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(await rig.LeftAfterAsync("lakes", 0.1));
        }

        Assert.False(woke.IsCompleted, "A client that left after 100 ms was taken for a doubt.");
        Assert.Equal(1_000, rig.ReadsOf("city"));
    }

    /// <summary>
    /// A read that waited long without a first chunk and was then cancelled: packets are swallowed, and the driver
    /// would only say so after the deadline. 5 s is more than the patience of 1 s, whether that is the limit itself or
    /// a deadline of which half counts.
    /// </summary>
    [Fact]
    public async Task A_read_cancelled_after_a_long_wait_without_a_chunk_is_a_doubt()
    {
        await using var rig = await ActiveAsync(TimeSpan.FromSeconds(1));
        rig.Read = (_, ct) => Hangs(ct);
        var woke = rig.State.UntilDoubtAsync(Ct);

        Assert.IsAssignableFrom<OperationCanceledException>(await rig.LeftAfterAsync("lakes", 5));

        await woke.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task A_read_cancelled_after_its_first_chunk_raises_no_doubt_however_long_it_took()
    {
        await using var rig = await ActiveAsync(TimeSpan.FromSeconds(1));
        rig.Read = (_, ct) => FirstThenHangs(ct);
        var woke = rig.State.UntilDoubtAsync(Ct);

        Assert.IsAssignableFrom<OperationCanceledException>(await rig.LeftAfterAsync("lakes", 60));

        Assert.False(woke.IsCompleted, "A read that had its first chunk was taken for a doubt.");

        static async IAsyncEnumerable<RawChunk> FirstThenHangs(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct
        )
        {
            await foreach (var chunk in Answers())
            {
                yield return chunk;
            }
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    public static TheoryData<string> AnswerKinds =>
        [
            "a chunk",
            "the end of an empty read",
            "a read error with SQLSTATE 42P01",
            "a statement timeout, 57014",
            "facts",
            "a refusal of a table",
            "an inspection error with SQLSTATE 42501",
        ];

    /// <summary>After a doubt, any answer counts, so a question that fails afterwards does not refuse.</summary>
    [Theory]
    [MemberData(nameof(AnswerKinds))]
    public async Task Any_answer_after_a_doubt_keeps_the_source_from_being_refused(string answer)
    {
        await using var rig = await ActiveAsync();
        rig.Read = (_, _) => Throws(Silent());
        await rig.MapAsync("lakes"); // the doubt
        rig.Read = (_, _) =>
            answer switch
            {
                "a chunk" => Answers(),
                "a read error with SQLSTATE 42P01" => Throws(Answered(ErrorKind.SourceUnavailable, "42P01")),
                "a statement timeout, 57014" => Throws(Answered(ErrorKind.Busy, "57014")),
                _ => Ends(),
            };
        rig.Inspect = (l, _) =>
            answer switch
            {
                "a refusal of a table" => Fails(
                    new MapvoltException(ErrorKind.InvalidParameter, "Table t.x does not exist.")
                ),
                "an inspection error with SQLSTATE 42501" => Fails(Answered(ErrorKind.SourceUnavailable, "42501")),
                _ => LoopRig.Fits(l),
            };

        if (answer is "facts" or "a refusal of a table" or "an inspection error with SQLSTATE 42501")
        {
            await Record.ExceptionAsync(async () =>
                await rig.Observed.Get("city").InspectAsync(rig.State.Current!.Layers["roads"].Definition, Ct)
            );
        }
        else
        {
            await rig.MapAsync("roads");
        }

        Assert.False(rig.State.Refuse("city"), $"{answer} did not count as an answer.");
        Assert.False(rig.State.IsRefused("city"));
    }

    /// <summary>A full pool and a client that leaves early are neither: the doubt stays, and the question decides.</summary>
    [Theory]
    [InlineData("full pool")]
    [InlineData("client left")]
    public async Task Neither_a_full_pool_nor_a_client_that_left_counts_as_an_answer(string neither)
    {
        await using var rig = await ActiveAsync(TimeSpan.FromSeconds(1));
        rig.Read = (_, _) => Throws(Silent());
        await rig.MapAsync("lakes"); // the doubt

        if (neither == "full pool")
        {
            rig.Read = (_, _) => Throws(new MapvoltException(ErrorKind.Busy, "The server is busy."));
            await rig.MapAsync("roads");
        }
        else
        {
            rig.Read = (_, ct) => Hangs(ct);
            await rig.LeftAfterAsync("roads", 0.1);
        }

        Assert.True(rig.State.Refuse("city"), $"A {neither} counted as an answer.");
        Assert.True(rig.State.IsRefused("city"));
    }
}
