using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>A round of questions ends after 30 s, whatever the sources do. The clock is moved by hand.</summary>
public sealed class ActiveDocumentEndTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _never = TimeSpan.FromDays(1);

    /// <summary>The 20 s are over only if the round does not follow the clock of the test.</summary>
    private static Task<T> Guard<T>(Task<T> task) =>
        task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_source_that_never_answers_is_silent_after_30_s_and_the_answers_of_the_others_count()
    {
        var clock = new ManualClock();
        var (land, city) = (new TaskCompletionSource(), new TaskCompletionSource());
        var world = new SilentSourceWorld
        {
            Delay = l =>
            {
                (l.Source == "city" ? city : land).TrySetResult();
                return l.Source == "city" ? _never : TimeSpan.Zero;
            },
        };
        var text = Head + Layer("fields", "land") + Layer("lakes") + Layer("ponds");

        var compile = world.CompileActive(text, Known("lakes", "fields"), time: clock);
        await Guard(Task.WhenAny(Task.WhenAll(land.Task, city.Task), compile));
        clock.Advance(_limit);
        var result = await Guard(compile);

        Assert.Equal("new facts", result.Of("fields"));
        Assert.Equal("known facts, ask again", result.Of("lakes"));
        Assert.Equal(TableSilent + ", ask again", result.Of("ponds"));
        Assert.Equal(
            new ConfigurationError(
                3,
                3,
                "sources.city",
                "sources.city: 1 layer keeps what is known about its table. 1 layer is unavailable. Source city did not answer within 30 s."
            ),
            Assert.Single(result.Warnings)
        );
    }

    [Fact]
    public async Task A_source_with_500_layers_that_is_only_busy_is_asked_for_30_s_and_the_rest_is_silent()
    {
        var clock = new ManualClock();
        string[] names = [.. Enumerable.Range(0, 500).Select(i => $"l{i:000}")];
        var world = Without(ErrorKind.Busy, "city");
        world.Message = _ => "The database is busy.";
        world.Delay = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(1)); // what each question costs
            // The news of the end takes a moment. Nobody may ask 50 more questions in it, as no real clock allows.
            return clock.GetUtcNow() - DateTimeOffset.UnixEpoch < _limit ? TimeSpan.Zero : _never;
        };

        var text = Head + string.Concat(names.Select(n => Layer(n)));
        var result = await Guard(world.CompileActive(text, Known(names[250..]), time: clock));

        Assert.InRange(world.Asked.Length, 30, 30 + 2 * 8); // not less, and then only what ran side by side
        Assert.Equal(names, result.Unchecked);
        Assert.Equal(names[..250], result.Snapshot.Unavailable.Select(l => l.Definition.Name));
        Assert.Equal(
            "sources.city: 250 layers keep what is known about their tables. 250 layers are unavailable. The database is busy.",
            Assert.Single(result.Warnings).Message
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancel_by_the_caller_at_the_end_of_the_round_is_a_cancel(bool cancelFirst)
    {
        var clock = new ManualClock();
        using var cts = new CancellationTokenSource();
        var world = new SilentSourceWorld
        {
            Delay = _ =>
            {
                Action[] both = [cts.Cancel, () => clock.Advance(_limit)];
                Array.ForEach(cancelFirst ? both : [both[1], both[0]], a => a());
                return _never;
            },
        };

        var compile = world.CompileActive(Head + Layer("lakes"), Known("lakes"), ct: cts.Token, time: clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Guard(compile));
    }
}
