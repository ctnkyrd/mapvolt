using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The switch from one configuration to the next on tables that answer as a test says, and on a clock that it moves: when
/// the old one is closed, what its late requests get, and what its loop may still do.
/// </summary>
public sealed class SwitchTests
{
    private const string Changed = "The configuration changed while this request was waiting. Send it again.";
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(10);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig(FakeConfiguration first)
    {
        public ManualClock Clock { get; private init; } = new();
        public CapturedLog Log { get; } = new();
        public HostOptions Options { get; } = new();
        public FakeConfiguration First => first;
        public LiveConfigurations All { get; private set; } = null!;

        public static async Task<Rig> StartAsync(int deadline = 10, string[]? off = null)
        {
            var (clock, log) = (new ManualClock(), new CapturedLog());
            var first = await FakeConfiguration.CreateAsync(1, clock, new LoggerFactory([log]), deadline, off);
            var rig = new Rig(first) { Clock = clock, OldLog = log };
            var logger = new LoggerFactory([rig.Log]).CreateLogger<LiveConfigurations>();
            rig.All = new LiveConfigurations(first.Live, rig.Options, logger, clock);
            return rig;
        }

        /// <summary>The lines of the loop of the first configuration.</summary>
        public CapturedLog OldLog { get; private init; } = null!;

        public Task<FakeConfiguration> NextAsync(long revision = 2, int deadline = 10, string[]? off = null) =>
            FakeConfiguration.CreateAsync(revision, Clock, deadline: deadline, off: off);

        /// <summary>A request that stays inside until the returned source is completed.</summary>
        public (Task Request, TaskCompletionSource End) Enter()
        {
            var end = new TaskCompletionSource();
            return (All.Wrap(_ => end.Task)(new DefaultHttpContext()), end);
        }

        public Task SettledAsync() => All.UntilSettledAsync(Ct).WaitAsync(_limit, Ct);

        /// <summary>Until the closing waits on the clock for the requests that are inside.</summary>
        public Task WaitsForRequestsAsync() =>
            LoopRig.UntilAsync(() => Clock.Waits.Contains(First.Live.LongestReads), "the closing waits for requests");
    }

    [Fact]
    public async Task The_old_configuration_is_closed_once_after_its_last_request()
    {
        var rig = await Rig.StartAsync();
        var next = await rig.NextAsync();
        var ((one, endOne), (two, endTwo)) = (rig.Enter(), rig.Enter());

        rig.All.Switch(next.Live);

        Assert.Same(next.Live, rig.All.Active);
        Assert.Same(next.Live.State.Current, rig.All.Current);
        var (late, endLate) = rig.Enter(); // counts for the new one, so the old one does not wait for it
        await rig.WaitsForRequestsAsync();
        endOne.SetResult();
        await one;
        await SilentRig.SettleAsync();
        Assert.Equal((0, false), (rig.First.Disposals, rig.All.UntilSettledAsync(Ct).IsCompleted));
        endTwo.SetResult();
        await two;

        await rig.SettledAsync();
        Assert.Equal((1, true), (rig.First.Disposals, rig.First.Live.State.IsClosed));
        Assert.Equal((0, false), (next.Disposals, next.Live.State.IsClosed));
        endLate.SetResult();
        await late;
        await rig.All.DisposeAsync();
        Assert.Equal((1, 1), (rig.First.Disposals, next.Disposals));
        Assert.Empty(rig.Log.Lines);
    }

    [Fact]
    public async Task A_client_that_never_takes_its_answer_holds_the_old_one_for_the_longest_reads_only()
    {
        var rig = await Rig.StartAsync(deadline: 7);
        var next = await rig.NextAsync();
        var (request, end) = rig.Enter();
        rig.All.Switch(next.Live);
        await rig.WaitsForRequestsAsync();

        rig.Clock.Advance(TimeSpan.FromSeconds(26) - TimeSpan.FromTicks(1)); // 3 x 7 s + 5 s
        await SilentRig.SettleAsync();
        Assert.Equal(0, rig.First.Disposals);
        rig.Clock.Advance(TimeSpan.FromTicks(1));

        await rig.SettledAsync();
        Assert.Equal(1, rig.First.Disposals);
        end.SetResult(); // the client leaves at last
        await request;
        await rig.All.DisposeAsync();
        Assert.Equal((1, 1), (rig.First.Disposals, next.Disposals));
    }

    [Fact]
    public async Task Connections_that_cannot_be_closed_are_one_warning_and_the_next_switch_is_possible()
    {
        var rig = await Rig.StartAsync();
        rig.First.DisposalFails = new IOException("the socket");

        rig.All.Switch((await rig.NextAsync()).Live);
        await rig.SettledAsync();

        var line = Assert.Single(rig.Log.Lines);
        Assert.Equal((LogLevel.Warning, "the socket"), (line.Level, line.Error?.Message));
        rig.All.Switch((await rig.NextAsync(3)).Live);
        await rig.SettledAsync();
        Assert.Equal(3, rig.All.Current!.Revision);
    }

    [Fact]
    public async Task A_switch_needs_a_snapshot_and_no_open_one_that_was_replaced()
    {
        var rig = await Rig.StartAsync();
        var (next, third) = (await rig.NextAsync(), await rig.NextAsync(3));
        var like = next.Live;
        var empty = new LiveConfiguration(like.Document, new ServerState(), like.Renderer, like.Features, null, next);
        await rig.SettledAsync(); // nothing was replaced yet

        Assert.Throws<InvalidOperationException>(() => rig.All.Switch(empty));
        Assert.Same(rig.First.Live, rig.All.Active);
        var (request, end) = rig.Enter();
        rig.All.Switch(next.Live);
        Assert.Throws<InvalidOperationException>(() => rig.All.Switch(third.Live));

        Assert.Same(next.Live, rig.All.Active);
        Assert.Same(rig.First.Live, rig.All.Of(rig.First.Live.State.Current!)); // still open for its requests
        using var leaves = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waits = rig.All.UntilSettledAsync(leaves.Token);
        Assert.False(waits.IsCompleted);
        await leaves.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waits);
        end.SetResult();
        await request;
        await rig.SettledAsync();
        rig.All.Switch(third.Live);
        Assert.Same(third.Live, rig.All.Active);
    }

    [Fact]
    public async Task A_read_after_the_closing_gets_the_text_and_raises_no_doubt_against_the_new_source()
    {
        var rig = await Rig.StartAsync();
        var next = await rig.NextAsync();
        var (old, state) = (rig.First.Live.State.Current!, rig.First.Live.State);
        var goOn = new TaskCompletionSource();
        rig.First.Read = _ => ClosedUnder(goOn.Task);
        var open = await Assert.ThrowsAsync<ObjectDisposedException>(() => ReadAsync(goOnFirst: true));
        Assert.Equal("connections", open.ObjectName); // nothing is closed: a mistake of ours stays one
        goOn = new TaskCompletionSource();
        var running = ReadAsync(goOnFirst: false);

        rig.All.Switch(next.Live);
        await rig.SettledAsync();
        rig.First.Read = _ => SilentRig.Ends(); // it would still answer, but nobody may ask it
        goOn.SetResult();

        Func<Task>[] late =
        [
            () => running,
            () => ReadAsync(goOnFirst: false),
            () => Task.FromResult(rig.All.Of(old)),
            async () => await new ConfigurationRenderer(rig.All).RenderAsync(old, null!, Ct),
        ];
        foreach (var step in late)
        {
            var refusal = await Assert.ThrowsAsync<MapvoltException>(step);
            Assert.Equal((ErrorKind.Busy, Changed), (refusal.Kind, refusal.Message));
        }
        foreach (var one in new[] { state, next.Live.State })
        {
            Assert.True(one.Works("city") && one.DownSources.Length == 0 && !one.UntilDoubtAsync(Ct).IsCompleted);
        }

        async Task ReadAsync(bool goOnFirst)
        {
            if (goOnFirst)
            {
                goOn.SetResult();
            }
            var query = new LayerQuery(old.Layers["lakes"], QueryPurpose.Map, null, null, null, 1, 0, null);
            await foreach (var chunk in rig.First.Sources.Get("city").ReadAsync([query], null!, Ct))
            {
                chunk.Dispose();
            }
        }

        async IAsyncEnumerable<RawChunk> ClosedUnder(Task until)
        {
            await until;
            foreach (var chunk in Array.Empty<RawChunk>())
            {
                yield return chunk;
            }
            throw new ObjectDisposedException("connections");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_loop_in_the_middle_of_a_round_says_and_changes_nothing_after_the_switch(bool isReplaced)
    {
        var rig = await Rig.StartAsync(off: ["lakes"]);
        var before = rig.First.Live.State.Current;
        var (asked, answer) = (new TaskCompletionSource<CancellationToken>(), new TaskCompletionSource<LayerFacts>());
        rig.First.Inspect = (_, ct) =>
        {
            asked.TrySetResult(ct);
            return answer.Task; // it does not listen to its token
        };
        await rig.All.StartAsync(Ct);
        var round = await asked.Task.WaitAsync(_limit, Ct);

        if (isReplaced)
        {
            rig.All.Switch((await rig.NextAsync()).Live);
            await LoopRig.UntilAsync(() => round.IsCancellationRequested, "the loop is asked to stop");
        }
        answer.SetResult(await LoopRig.Fits(before!.Unavailable[0].Definition));

        if (isReplaced)
        {
            await rig.SettledAsync();
            Assert.Same(before, rig.First.Live.State.Current);
            Assert.Empty(FakeConfiguration.AfterLoad(rig.OldLog));
            return;
        }
        await LoopRig.UntilAsync(() => FakeConfiguration.AfterLoad(rig.OldLog).Length > 0, "the layer can be drawn");
        Assert.NotSame(before, rig.First.Live.State.Current);
        await rig.All.StopAsync(Ct);
    }

    [Fact]
    public async Task The_loop_of_the_new_configuration_asks_what_was_not_checked_and_keeps_the_revision()
    {
        var rig = await Rig.StartAsync();
        var next = await rig.NextAsync(2, off: ["parks"]);
        next.Inspect = (layer, _) => LoopRig.Fits(layer);
        await SilentRig.SettleAsync();
        Assert.Empty(next.Asked); // not before it is active

        rig.All.Switch(next.Live);
        await LoopRig.UntilAsync(() => next.Live.State.Current!.Layers.Count == 3, "parks can be drawn");
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        await SilentRig.SettleAsync();

        Assert.Equal(["parks"], next.Asked);
        Assert.Equal(2, rig.All.Current!.Revision);
        Assert.Same(next.Live, rig.All.Of(rig.All.Current));
        await rig.All.StopAsync(Ct).WaitAsync(_limit, Ct);
    }

    [Fact]
    public async Task A_stop_during_the_closing_closes_both_without_waiting_for_the_requests()
    {
        var rig = await Rig.StartAsync();
        var next = await rig.NextAsync();
        var (request, end) = rig.Enter();
        rig.All.Switch(next.Live);
        await rig.WaitsForRequestsAsync();

        await rig.All.StopAsync(Ct).WaitAsync(_limit, Ct);
        await rig.All.DisposeAsync().AsTask().WaitAsync(_limit, Ct);

        Assert.Equal((1, 1), (rig.First.Disposals, next.Disposals));
        end.SetResult();
        await request;
        Assert.Empty(rig.Log.Lines);
    }

    [Theory]
    [InlineData(7, 20, 22, 22)]
    [InlineData(20, 7, 22, 9)]
    public async Task The_shutdown_time_fits_both_while_both_are_open_and_then_the_active_one(
        int first,
        int second,
        int both,
        int after
    )
    {
        var rig = await Rig.StartAsync(first);
        var (request, end) = rig.Enter();

        rig.All.Switch((await rig.NextAsync(deadline: second)).Live);
        Assert.Equal(TimeSpan.FromSeconds(both), rig.Options.ShutdownTimeout);
        end.SetResult();
        await request;
        await rig.SettledAsync();

        Assert.Equal(TimeSpan.FromSeconds(after), rig.Options.ShutdownTimeout);
    }
}
