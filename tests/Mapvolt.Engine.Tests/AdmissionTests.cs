using System.Diagnostics;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Scene;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>
/// The door of the maps share. A heavy map waits there as long as its deadline allows. From the moment it reaches the
/// door, maps that fit may pass it for a quarter of the deadline, but at most for half of the time it has left. After
/// that nobody who comes later gets in before it.
/// </summary>
/// <remarks>
/// A test that needs the first quarter gives the heavy map ten minutes, so no machine is too slow for it. A test that
/// needs the time after it waits for the clock of the map itself, and has three quarters of the deadline left.
/// </remarks>
public sealed class AdmissionTests(ITestOutputHelper output)
{
    private const int Large = 1_320; // holds 18.1 of 24 MB
    private const int Middle = 800; // 9.3 MB, also heavy here
    private const int Small = 64; // 4.2 MB
    private const double Long = 600;
    private const double Short = 4;

    // ---- 1 and 2: who may pass

    [Fact]
    public async Task A_small_map_that_fits_passes_a_heavy_one()
    {
        await using var scene = new Scene();
        var other = scene.Take(10_000_000);
        var heavy = scene.Guest("heavy", Large, Long).Arrive();

        for (var i = 0; i < 3; i++)
        {
            await scene.Guest($"small{i}", Small).Arrive().PictureAsync();
        }

        Assert.False(heavy.HasRead);
        other.Dispose();
        await heavy.PictureAsync();
        scene.World.AssertIdle();
    }

    [Fact]
    public async Task After_a_quarter_of_its_deadline_nobody_who_comes_later_passes_a_heavy_map()
    {
        await using var scene = new Scene();
        var other = scene.Take(10_000_000);
        var heavy = scene.Guest("heavy", Large, Short).Hold().Arrive();
        await heavy.QuarterIsOverAsync();

        // Both are held: a map that reads and draws takes and returns memory, so the sum would depend on the moment.
        var small = scene.Guest("small", Small).Hold().Arrive();

        Assert.Equal(10_000_000, scene.Held); // it fits, and waits
        other.Dispose();
        Assert.Equal(AtTheStart(Large) + AtTheStart(Small), scene.Held); // now there is room for both
        await heavy.GetsInAsync();
        small.Go();
        await small.PictureAsync();
        heavy.Go();
        await heavy.PictureAsync();
        scene.World.AssertIdle();
    }

    /// <summary>
    /// It reaches the door with 2 of its 8 seconds left, so others may pass it for one second and not for the quarter,
    /// which would end with its deadline. The stream by itself never leaves room for it, see below.
    /// </summary>
    [Fact]
    public async Task A_heavy_map_whose_permit_came_late_lets_others_pass_for_half_of_what_is_left()
    {
        await using var scene = new Scene();
        await using var stream = new Stream(scene.World);
        await UntilAsync(() => stream.Entered >= 20, "small maps should arrive");
        var slots = scene.World.Slots;
        CpuSlots.HeavyPermit[] permits = [.. Enumerable.Range(0, slots.HeavyCount).Select(_ => slots.TryEnterHeavy()!)];
        var heavy = scene.Guest("heavy", Large, deadline: 8).Arrive();
        await UntilAsync(() => heavy.Clock.ElapsedMilliseconds > 6_000, "time should pass");

        var before = stream.Entered;
        Array.ForEach(permits, permit => permit.Dispose());
        await heavy.GetsInAsync();

        var passed = stream.Entered - before;
        output.WriteLine($"in after {heavy.Clock.ElapsedMilliseconds} ms, passed by {passed} maps");
        Assert.True(passed > 50, $"Only {passed} maps passed: the door was closed at once."); // 8 may wait there
        await heavy.PictureAsync(); // or it would have ended with its deadline
        await stream.DisposeAsync();
        scene.World.AssertIdle();
    }

    /// <summary>The small map has come in the first quarter and did not fit. It is still the one who came later.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_small_map_that_waits_behind_a_heavy_one_passes_it_only_in_the_first_quarter(bool isOver)
    {
        await using var scene = new Scene();
        var rest = scene.Take(19_000_000);
        var place = scene.LeaveFree(0);
        var heavy = scene.Guest("heavy", Large, isOver ? Short : Long).Arrive();
        var small = scene.Guest("small", Small).Hold().Arrive();
        Assert.Equal(24_000_000, scene.Held);
        if (isOver)
        {
            await heavy.QuarterIsOverAsync();
        }

        place.Dispose(); // 5 MB: enough for the small one

        Assert.Equal(19_000_000 + (isOver ? 0 : AtTheStart(Small)), scene.Held);
        Assert.False(heavy.HasRead);
        if (!isOver)
        {
            await small.GetsInAsync();
        }
        rest.Dispose();
        await heavy.PictureAsync();
        small.Go();
        await small.PictureAsync();
        scene.World.AssertIdle();
    }

    /// <summary>
    /// The stream alone never leaves room: in a trial of 10 seconds at most 7.0 of the 18.1 MB were free. So the
    /// heavy map gets in only because the small ones are kept back.
    /// </summary>
    [Fact]
    public async Task A_heavy_map_is_drawn_within_its_deadline_while_small_ones_arrive_without_a_pause()
    {
        await using var scene = new Scene();
        await using var stream = new Stream(scene.World);
        await UntilAsync(() => stream.Entered >= 20, "small maps should arrive");

        var heavy = scene.Guest("heavy", Large, deadline: 8).Arrive();
        var before = stream.Entered;
        await heavy.GetsInAsync();

        output.WriteLine($"in after {heavy.Clock.ElapsedMilliseconds} ms, passed by {stream.Entered - before} maps");
        await heavy.PictureAsync(); // or it would have ended with its deadline
        await stream.DisposeAsync();
        scene.World.AssertIdle();
    }

    /// <summary>It holds what the heavy map waits for. If the closed door stopped it, both would wait for ever.</summary>
    [Fact]
    public async Task A_closed_door_stops_nobody_who_is_inside()
    {
        await using var scene = new Scene();
        var inside = scene.Guest("inside", Small).Hold();
        inside.Source["inside"] = Parcels(60_000, extent: 60, size: 1); // about 4 MB more than at the start
        inside.Arrive();
        await inside.GetsInAsync();
        var other = scene.Take(8_000_000);
        var heavy = scene.Guest("heavy", Large, Short).Arrive();
        await heavy.QuarterIsOverAsync();
        Assert.False(heavy.HasRead);

        inside.Go();
        using (var result = await inside.Map)
        {
            Assert.Equal(60_000, result.FeatureCount);
        }

        Assert.False(heavy.HasRead);
        other.Dispose();
        await heavy.PictureAsync();
        scene.World.AssertIdle();
    }

    // ---- 3: the end of a heavy map that waits

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_heavy_map_waits_until_its_deadline_and_not_longer(bool forPermit)
    {
        await using var scene = new Scene(slots: 2, patience: TimeSpan.FromMilliseconds(50));
        var permit = forPermit ? scene.World.Slots.TryEnterHeavy() : null;
        var other = scene.Take(forPermit ? 1_000_000 : 10_000_000);
        var before = scene.Held;

        var heavy = scene.Guest("heavy", Large, deadline: 1).Arrive();
        var error = await heavy.BusyAsync();

        Assert.True(heavy.Clock.ElapsedMilliseconds > 900, $"It ended after {heavy.Clock.ElapsedMilliseconds} ms");
        // For a permit two timers of the same length run, and either may be the first.
        string[] texts =
        [
            "The map was not finished within 1 seconds. Try again, or zoom in.",
            .. forPermit ? ["The server is busy."] : Array.Empty<string>(),
        ];
        Assert.Contains(error.Message, texts);
        Assert.Equal(0, heavy.Source.Calls);
        Assert.Equal(before, scene.Held);
        Assert.StartsWith(
            $"1 maps refused as busy: {(forPermit ? "heavy permit" : "memory at the start")} 1.",
            scene.World.Budget.Load.TakeReport(),
            StringComparison.Ordinal
        );
        permit?.Dispose();
        other.Dispose();
        scene.World.AssertIdle();
        await scene.Guest("next", Large).Arrive().PictureAsync();
    }

    public enum Step
    {
        Permit,
        Door,
        Reading,
        Slot,
        Decoding,
        Drawing,
        Encoding,
        Sending,
    }

    [Theory]
    [InlineData(Step.Permit)]
    [InlineData(Step.Door)]
    [InlineData(Step.Reading)]
    [InlineData(Step.Slot)]
    [InlineData(Step.Decoding)]
    [InlineData(Step.Drawing)]
    [InlineData(Step.Encoding)]
    [InlineData(Step.Sending)]
    public async Task A_client_that_leaves_gives_everything_back_at_each_step(Step step)
    {
        // One permit, so the next heavy map needs the one of this map.
        await using var scene = new Scene(slots: 2);
        var slots = scene.World.Slots;
        var permit = step == Step.Permit ? slots.TryEnterHeavy() : null;
        var other = scene.Take(step == Step.Door ? 10_000_000 : 1_000_000);
        var before = scene.Held;
        var heavy = scene.Guest("heavy", Large);
        IDisposable[] taken = [];
        switch (step)
        {
            case Step.Reading:
                heavy.Hold();
                break;
            case Step.Slot:
                taken = [await RentAsync(), await RentAsync()];
                break;
            case Step.Decoding:
                heavy.Source.BeforeDecode = heavy.Leave;
                break;
            case Step.Drawing:
                scene.OnDraw = _ => heavy.Leave();
                break;
            case Step.Encoding:
                scene.OnEncode = heavy.Leave;
                break;
        }

        heavy.Arrive();
        switch (step)
        {
            case Step.Permit or Step.Door:
                Assert.Equal(before, scene.Held);
                heavy.Leave();
                break;
            case Step.Reading:
                await heavy.GetsInAsync();
                heavy.Leave();
                break;
            case Step.Slot:
                await UntilAsync(() => slots.Waiting == 1, "the map should wait for a slot");
                heavy.Leave();
                break;
            case Step.Sending:
                (await heavy.Map).Dispose(); // the protocol does this when the connection is gone
                break;
        }
        if (step != Step.Sending)
        {
            await heavy.GoneAsync();
        }

        Array.ForEach(taken, slot => slot.Dispose());
        Assert.Equal(before, scene.Held);
        Assert.Equal(step == Step.Permit ? 1 : 0, slots.HeavyInUse);
        Assert.Equal(step is Step.Permit or Step.Door ? 0 : 1, heavy.Source.Calls);
        permit?.Dispose();
        other.Dispose();
        scene.World.AssertIdle();
        scene.OnDraw = null;
        scene.OnEncode = null;
        await scene.Guest("next", Large).Arrive().PictureAsync();
        scene.World.AssertIdle();

        async Task<IDisposable> RentAsync() =>
            await slots.RentAsync(TimeSpan.Zero, begins: false, TestContext.Current.CancellationToken);
    }

    /// <summary>No memory comes back at that moment, so nothing else would open the door for them.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_door_opens_when_the_heavy_map_before_it_gives_up(bool byDeadline)
    {
        await using var scene = new Scene();
        var other = scene.Take(10_000_000);
        var heavy = scene.Guest("heavy", Large, byDeadline ? 3 : Short).Arrive();
        await heavy.QuarterIsOverAsync();
        var small = scene.Guest("small", Small).Arrive();

        if (byDeadline)
        {
            await heavy.BusyAsync();
        }
        else
        {
            Assert.Equal(10_000_000, scene.Held);
            heavy.Leave();
            await heavy.GoneAsync();
        }

        await small.PictureAsync();
        other.Dispose();
        scene.World.AssertIdle();
    }

    // ---- 4: a small map has the patience of a slot

    /// <summary>The header Retry-After comes with every 503, and the tests of WMS check it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_small_map_waits_for_two_seconds_and_is_refused(bool behindAHeavyOne)
    {
        await using var scene = new Scene(patience: MapRules.Default.Patience);
        var other = behindAHeavyOne ? scene.Take(10_000_000) : scene.LeaveFree(1_000_000);
        var heavy = behindAHeavyOne ? scene.Guest("heavy", Large, deadline: 8).Arrive() : null;
        await (heavy?.QuarterIsOverAsync() ?? Task.CompletedTask);

        var small = scene.Guest("small", Small).Arrive();
        var error = await small.BusyAsync();

        Assert.Equal("The server is busy.", error.Message);
        Assert.InRange(small.Clock.ElapsedMilliseconds, 1_900, 20_000); // the deadline is 30 seconds
        Assert.Equal(0, small.Source.Calls);
        Assert.StartsWith(
            "1 maps refused as busy: memory at the start 1.",
            scene.World.Budget.Load.TakeReport(),
            StringComparison.Ordinal
        );
        other.Dispose();
        await (heavy?.PictureAsync() ?? Task.CompletedTask);
        scene.World.AssertIdle();
    }

    // ---- 5: several heavy maps

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Heavy_maps_that_need_the_same_keep_their_order(bool isOver)
    {
        await using var scene = new Scene();
        var other = scene.Take(10_000_000);
        Guest[] heavy =
        [
            .. Enumerable
                .Range(0, 3)
                .Select(i => scene.Guest($"heavy{i}", Large, isOver ? Short : Long).Hold().Arrive()),
        ];
        if (isOver)
        {
            await heavy[^1].QuarterIsOverAsync();
        }

        other.Dispose();
        for (var i = 0; i < heavy.Length; i++)
        {
            await heavy[i].GetsInAsync();
            Assert.Equal(AtTheStart(Large), scene.Held); // one at a time
            Assert.Equal(i + 1, heavy.Count(map => map.HasRead));
            heavy[i].Go();
            await heavy[i].PictureAsync();
        }
        scene.World.AssertIdle();
    }

    /// <summary>The second one fits. It may pass the first one as a small map may, so no longer than for a quarter.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_heavy_map_that_does_not_fit_blocks_one_behind_it_only_after_its_quarter(bool isOver)
    {
        await using var scene = new Scene();
        var rest = scene.Take(14_000_000);
        var place = scene.LeaveFree(5_000_000);
        var first = scene.Guest("first", Large, isOver ? Short : Long).Hold().Arrive();
        var second = scene.Guest("second", Middle, Long).Hold().Arrive();
        Assert.Equal(19_000_000, scene.Held);
        if (isOver)
        {
            await first.QuarterIsOverAsync();
        }
        else
        {
            await scene.Guest("small", Small).Arrive().PictureAsync(); // it passes both
        }

        place.Dispose();

        Assert.Equal(14_000_000 + (isOver ? 0 : AtTheStart(Middle)), scene.Held);
        if (!isOver)
        {
            await second.GetsInAsync();
        }
        second.Go();
        Assert.False(first.HasRead);
        rest.Dispose();
        await first.GetsInAsync();
        first.Go();
        await first.PictureAsync();
        await second.PictureAsync();
        scene.World.AssertIdle();
    }

    /// <summary>The first one still lets others pass. That is no right to pass the second one, whose quarter is over.</summary>
    [Fact]
    public async Task The_quarter_of_each_heavy_map_counts_and_not_only_that_of_the_first()
    {
        await using var scene = new Scene();
        var other = scene.Take(16_000_000);
        var first = scene.Guest("first", Large, Long).Arrive();
        var second = scene.Guest("second", Middle, Short).Hold().Arrive();
        await second.QuarterIsOverAsync();

        var small = scene.Guest("small", Small).Arrive();

        Assert.Equal(16_000_000, scene.Held);
        other.Dispose();
        second.Go();
        await first.PictureAsync();
        await second.PictureAsync();
        await small.PictureAsync();
        scene.World.AssertIdle();
    }

    /// <summary>
    /// Eight clients that ask for one small map after the other. Five fit. A map ends when three newer ones have got
    /// in, so three places are always taken; if nobody gets in any more, it ends after a moment.
    /// </summary>
    private sealed class Stream : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task[] _clients;
        private int _entered;

        public Stream(World world)
        {
            var source = world.Add("stream");
            source["stream"] = Parcels(40, extent: 60);
            source.BeforeChunk = async (_, ct) =>
            {
                var mine = Interlocked.Increment(ref _entered);
                var clock = Stopwatch.StartNew();
                while (Entered < mine + 3 && clock.ElapsedMilliseconds < 100)
                {
                    await Task.Delay(1, ct);
                }
            };
            var request = Request(Small, Small, Layer("stream", Style(Rule(new Rgba(200, 40, 40, 255))), "stream"));
            world.Limits = Limits(30);
            var snapshot = world.Snapshot;
            _clients = [.. Enumerable.Range(0, 8).Select(_ => Task.Run(AskAsync))];

            async Task AskAsync()
            {
                while (!_stop.IsCancellationRequested)
                {
                    try
                    {
                        (await world.Renderer.RenderAsync(snapshot, request, _stop.Token)).Dispose();
                    }
                    catch (OperationCanceledException) { }
                    catch (MapvoltException e) when (e.Kind == ErrorKind.Busy) { }
                }
            }
        }

        public int Entered => Volatile.Read(ref _entered);

        public async ValueTask DisposeAsync()
        {
            if (!_stop.IsCancellationRequested)
            {
                await _stop.CancelAsync();
                await WithinAsync(Task.WhenAll(_clients), "the small maps should end");
            }
        }
    }
}
