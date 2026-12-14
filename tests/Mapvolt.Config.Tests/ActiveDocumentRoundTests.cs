using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>One round of questions: no source holds up another one, and nothing holds up the end of the round.</summary>
public sealed class ActiveDocumentRoundTests
{
    private const int AtOnce = 8; // questions to one source
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Waits for what must happen without a clock. The 10 s pass only in a test that fails.</summary>
    private static async Task Happens(Task task, string what)
    {
        await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.True(task.IsCompleted, $"This did not happen: {what}.");
    }

    /// <summary>Compiles on another thread, with one function that answers for all sources.</summary>
    private static Task<ActiveResult> Compile(
        string text,
        Func<LayerDefinition, CancellationToken, Task<LayerFacts>> answer,
        IReadOnlyDictionary<string, LayerFacts>? known = null,
        IReadOnlySet<string>? ask = null,
        ManualClock? clock = null,
        CancellationToken? ct = null
    )
    {
        var (document, stop) = (Parse(text), ct ?? TestContext.Current.CancellationToken);
        var sources = new FakeSources(new FakeSource { Behaviour = (l, token) => new(answer(l, token)) });
        var (map, time) = (new FakeProjection(), clock ?? new ManualClock());
        var compile = async () =>
            await SnapshotCompiler.CompileActiveAsync(document, 7, sources, map, stop, known, ask, time);
        return Task.Run(compile);
    }

    private static string Layers(int count, string source = "city") =>
        string.Concat(Enumerable.Range(0, count).Select(i => Layer($"{source}{i}", source)));

    private static MapvoltException Busy => new(ErrorKind.Busy, "It is busy.");

    [Theory]
    [InlineData(8)]
    [InlineData(40)]
    public async Task A_healthy_source_is_asked_in_the_first_round_behind_a_source_that_never_answers(int layers)
    {
        var (clock, full, land, asked) = (new ManualClock(), Signal(), Signal(), 0);
        async Task<LayerFacts> Answer(LayerDefinition layer, CancellationToken token)
        {
            if (layer.Source == "land")
            {
                land.SetResult();
                return Facts(RowsNow);
            }

            _ = Interlocked.Increment(ref asked) == AtOnce && full.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw Busy;
        }

        var compile = Compile(Head + Layers(layers) + Layer("fields", "land"), Answer, clock: clock);
        await Happens(full.Task, "city has 8 questions");
        await Happens(land.Task, "land is asked while city has 8 questions");
        clock.Advance(_limit);
        await Happens(compile, "the round ends");
        var result = await compile;
        Assert.Equal("new facts", result.Of("fields"));
        Assert.Equal(layers, result.Unchecked.Length);
        Assert.Equal("sources.city", Assert.Single(result.Warnings).Path);
    }

    [Fact]
    public async Task A_source_gets_at_most_8_questions_at_once_and_two_sources_together_get_more()
    {
        var (many, asked) = (Signal(), 0);
        var running = new ConcurrentDictionary<string, int>();
        var seen = new ConcurrentBag<int>();
        async Task<LayerFacts> Answer(LayerDefinition layer, CancellationToken token)
        {
            seen.Add(running.AddOrUpdate(layer.Source, 1, (_, n) => n + 1));
            _ = Interlocked.Increment(ref asked) > AtOnce && many.TrySetResult(); // until then all of them wait
            await many.Task;
            await Task.Yield();
            running.AddOrUpdate(layer.Source, 0, (_, n) => n - 1);
            return Facts(RowsNow);
        }
        var compile = Compile(Head + Layers(60) + Layers(60, "land"), Answer);
        await Happens(many.Task, "two sources have more than 8 questions together");
        await Happens(compile, "the round ends");
        Assert.Empty((await compile).Unchecked);
        Assert.InRange(seen.Max(), 1, AtOnce);
    }

    /// <summary>
    /// The 24 slow layers fill the 30 s of every round. A healthy one is missed only if it comes after all of them, a
    /// chance of 1 in 25. That one of the 76 is missed in all 12 rounds has a chance below 1 in 10^14.
    /// </summary>
    [Fact]
    public async Task Slow_layers_at_the_front_of_the_document_do_not_keep_the_others_off_for_ever()
    {
        string[] slow = [.. Enumerable.Range(0, 3 * AtOnce).Select(i => $"city{i}")];
        var known = new Dictionary<string, LayerFacts>();
        HashSet<string>? ask = null;
        for (var round = 0; round < 12 && ask?.Count != slow.Length; round++)
        {
            var (clock, group, count) = (new ManualClock(), Signal(), 0);
            async Task<LayerFacts> Answer(LayerDefinition layer, CancellationToken token)
            {
                if (!slow.Contains(layer.Name))
                {
                    return Facts(RowsNow);
                }

                // Eight slow ones fill all places of the source. Then 10 s pass, and these eight end.
                var mine = Volatile.Read(ref group);
                if (Interlocked.Increment(ref count) % AtOnce == 0)
                {
                    Volatile.Write(ref group, Signal());
                    clock.Advance(TimeSpan.FromSeconds(10));
                    mine.SetResult();
                }

                await mine.Task;
                throw Busy;
            }
            var compile = Compile(Head + Layers(100), Answer, known, ask, clock);
            await Happens(compile, $"round {round} ends");
            var result = await compile;
            known = result.Snapshot.InOrder.ToDictionary(l => l.Definition.Name, l => l.Facts);
            ask = [.. result.Unchecked];
        }

        Assert.Equal(slow.Order(), ask!.Order());
    }

    private static readonly Dictionary<string, string> _outcomes = new()
    {
        ["limit"] = "unchecked: city0 city1",
        ["cancel"] = "cancelled",
        ["bug"] = "a bug",
        ["all answered"] = "unchecked: ",
    };

    public static MatrixTheoryData<string, string> Ends => new(_outcomes.Keys, ["returns", "blocks", "throws"]);

    /// <summary>
    /// The source does not look at its token. It only registers a callback, like a driver that sends a cancel to its
    /// database. The clock moves only for the limit, so a bug that waits for the limit never comes through.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ends))]
    public async Task Nothing_holds_up_the_end_of_a_round_and_the_question_is_told_to_stop(string end, string callback)
    {
        using var cts = new CancellationTokenSource();
        var (clock, asked, told, questions) = (new ManualClock(), Signal(), Signal(), 0);
        var unblock = new ManualResetEventSlim();
        Action misbehave =
            callback == "blocks" ? unblock.Wait
            : callback == "throws" ? () => throw new InvalidOperationException("the callback")
            : () => { };
        async Task<LayerFacts> Answer(LayerDefinition layer, CancellationToken token)
        {
            if (layer.Source == "land")
            {
                await asked.Task;
                throw new InvalidOperationException("a bug");
            }

            token.Register(() =>
            {
                told.TrySetResult();
                misbehave();
            });
            _ = Interlocked.Increment(ref questions) == 2 && asked.TrySetResult();
            return end == "all answered" ? Facts(RowsNow) : await new TaskCompletionSource<LayerFacts>().Task;
        }

        var bad = end == "bug" ? Layer("bad", "land") : "";
        var compile = Compile(Head + Layers(2) + bad, Answer, clock: clock, ct: cts.Token);
        try
        {
            await Happens(asked.Task, "both layers are asked");
            var passes = end == "limit" ? _limit : TimeSpan.Zero;
            var triggered = end == "cancel" ? cts.CancelAsync() : Task.Run(() => clock.Advance(passes), cts.Token);
            await Happens(compile, "the round ends");
            await Happens(triggered, "the clock or the caller goes on");
            await triggered; // sees no exception of the callback: in a real timer it would end the process
            await Happens(end == "all answered" ? compile : told.Task, "the question is told to stop");
            var thrown = await Record.ExceptionAsync(() => compile);
            var outcome =
                thrown is null ? $"unchecked: {string.Join(' ', (await compile).Unchecked)}"
                : thrown is OperationCanceledException ? "cancelled"
                : thrown.Message;
            Assert.Equal(_outcomes[end], outcome);
        }
        finally
        {
            unblock.Set();
        }
    }

    [Fact]
    public async Task What_fails_after_the_end_of_the_round_is_not_an_unobserved_exception()
    {
        var unobserved = new ConcurrentBag<string>();
        void Collect(object? sender, UnobservedTaskExceptionEventArgs e) =>
            unobserved.Add(e.Exception.Flatten().InnerExceptions[0].Message);

        TaskScheduler.UnobservedTaskException += Collect;
        await FailLate();
        for (var i = 0; i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Yield();
        }

        TaskScheduler.UnobservedTaskException -= Collect;
        Assert.DoesNotContain(unobserved, message => message.StartsWith("late ", StringComparison.Ordinal));
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // when it has returned, nothing holds its tasks any more
    private static async Task FailLate()
    {
        var (clock, asked, told) = (new ManualClock(), Signal(), Signal());
        var answer = new TaskCompletionSource<LayerFacts>();
        Task<LayerFacts> Answer(LayerDefinition layer, CancellationToken token)
        {
            token.Register(() =>
            {
                told.SetResult();
                throw new InvalidOperationException("late callback");
            });
            asked.SetResult();
            return answer.Task;
        }

        var compile = Compile(Head + Layer("lakes"), Answer, clock: clock);
        await Happens(asked.Task, "city is asked");
        await Record.ExceptionAsync(() => Task.Run(() => clock.Advance(_limit))); // has a test of its own
        await Happens(compile, "the round ends");
        await Happens(told.Task, "the question is told to stop");
        answer.SetException(new InvalidOperationException("late answer"));
    }

    [Fact]
    public async Task Known_facts_without_a_list_of_warnings_are_drawn()
    {
        var known = new Dictionary<string, LayerFacts> { ["lakes"] = Facts(RowsBefore) with { Warnings = default } };
        var result = await Without(ErrorKind.SourceUnavailable, "city").CompileActive(Head + Layer("lakes"), known);
        Assert.Equal("known facts, ask again", result.Of("lakes"));
    }

    [Fact]
    public async Task The_rules_of_an_unavailable_layer_point_to_no_condition()
    {
        var text = Head + Layer("lakes", body: Filled("#010203", "{ class: x }"));
        var result = await Without(ErrorKind.Busy, "city").CompileActive(text, known: null);
        Assert.Equal(-1, result.Snapshot.Unavailable[0].Styles[0].Rules[0].Condition);
    }

    [Theory]
    [InlineData(GeometryKind.Point, true)]
    [InlineData(GeometryKind.Line, false)] // only the answer that does not fit tells the kind
    public async Task The_default_style_of_an_unavailable_layer_fits_its_kind(GeometryKind kind, bool isKnown)
    {
        var text = Head + Layer("lakes", body: NeedsClass);
        var known = new Dictionary<string, LayerFacts> { ["lakes"] = Facts(RowsNow) with { OnlyKind = kind } };
        var normal = await new SilentSourceWorld { Answer = _ => known["lakes"] }.Compile(text, running: null);
        var world = new SilentSourceWorld { Answer = _ => OtherColumns with { OnlyKind = isKnown ? null : kind } };
        var result = await world.CompileActive(text, isKnown ? known : null);
        Assert.Equal(Dump(normal.Snapshot!.InOrder[0].Styles), Dump(result.Snapshot.Unavailable[0].Styles));
    }

    [Fact]
    public async Task The_warning_prefers_a_source_that_is_down_to_a_busy_one_and_100_other_warnings_do_not_hide_it()
    {
        var crs = string.Join(", ", Enumerable.Range(20001, 100).Select(id => $"\"EPSG:{id}\""));
        var busy = Signal();
        async Task<LayerFacts> Answer(LayerDefinition layer, CancellationToken token)
        {
            if (layer.Name == "city0")
            {
                busy.SetResult();
                throw Busy;
            }

            await busy.Task;
            throw new MapvoltException(ErrorKind.SourceUnavailable, "It is down.");
        }
        var result = await Compile($"server: {{ crs: [{crs}] }}\n{Head}{Layers(2)}", Answer);
        var warning = Assert.Single(result.Warnings, w => w.Path == "sources.city");
        Assert.Equal("sources.city: 2 layers are unavailable. It is down.", warning.Message);
    }
}
