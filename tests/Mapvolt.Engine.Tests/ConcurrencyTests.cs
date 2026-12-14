using System.Diagnostics;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

public sealed class ConcurrencyTests(ITestOutputHelper output)
{
    private static readonly Rgba _red = new(200, 40, 40, 255);

    private static readonly MapLayer _parcels = Layer(
        "parcels",
        Style(Rule(_red, new Stroke(new Rgba(0, 0, 0, 255), 1, [], _red, 1))) with
        {
            Opacity = 0.5f,
        }
    );

    [Fact]
    public async Task Memory_slots_and_queries_come_back_whatever_happens()
    {
        // 1,600 maps, 8 at a time. Half are cancelled at a random moment, others run into errors and limits.
        using var world = new World(slots: 3, encoder: new Render.PngEncoder());
        world.Source["parcels"] = Parcels(6_000);
        world.Source["broken"] = Parcels(4_000) is var rows ? [.. rows, rows[0] with { Rule = 99 }] : [];
        world.Source["small"] = Parcels(50);
        var expected = await world.BytesAsync(Request(128, 128, _parcels, Layer("small", Style(Rule(_red)))));
        world.Limits = world.Limits with { LiveRows = 11_000 };
        var (done, cancelled, limited, failed) = (0, 0, 0, 0);

        await Parallel.ForEachAsync(Enumerable.Range(0, 1_600), Options(8), async (i, _) =>
        {
            var random = new Random(i);
            using var cancel = new CancellationTokenSource();
            if (i % 2 == 0)
            {
                cancel.CancelAfter(TimeSpan.FromMicroseconds(random.Next(0, 25_000)));
            }
            var small = Layer("small", Style(Rule(_red)));
            MapLayer[] layers = (i % 10) switch
            {
                3 => [_parcels, _parcels, small], // too many rows
                7 => [small, Layer("broken", Style(Rule(_red)))],
                _ => [_parcels, small],
            };
            try
            {
                var bytes = await world.CancellableAsync(Request(128, 128, layers), cancel.Token);
                Assert.Equal(expected, bytes);
                Interlocked.Increment(ref done);
            }
            catch (OperationCanceledException e)
            {
                Assert.Equal(cancel.Token, e.CancellationToken);
                Interlocked.Increment(ref cancelled);
            }
            catch (MapvoltException e)
            {
                Assert.Equal(ErrorKind.LimitReached, e.Kind);
                Interlocked.Increment(ref limited);
            }
            catch (InvalidOperationException e)
            {
                Assert.Contains("without a rule", e.Message, StringComparison.Ordinal);
                Interlocked.Increment(ref failed);
            }
        });

        output.WriteLine($"done {done}, cancelled {cancelled}, limited {limited}, failed {failed}");
        world.AssertIdle();
        Assert.True(done > 100 && cancelled > 100 && limited == 160 && failed == 160);
        Assert.Equal(expected, await world.BytesAsync(Request(128, 128, _parcels, Layer("small", Style(Rule(_red))))));
        world.AssertIdle();
    }

    [Fact]
    public async Task A_slow_source_holds_no_slot()
    {
        using var world = new World(slots: 1);
        world.Source["parcels"] = Parcels(2_000);
        var read = new TaskCompletionSource();
        var decodes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource();
        world.Source.BeforeDecode = () => decodes.TrySetResult();
        world.Source.BeforeChunk = async (chunk, ct) =>
        {
            if (chunk == 1)
            {
                read.TrySetResult();
                await go.Task.WaitAsync(ct);
            }
        };
        var slow = world.BytesAsync(Request(128, 128, _parcels));
        await read.Task.WaitAsync(TestContext.Current.CancellationToken);
        // The slot is also free before the map works on its first chunk. Only after that has begun does it say something.
        await decodes.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await WaitUntil(() => world.Slots.InUse == 0);

        using (await world.Slots.RentAsync(TimeSpan.Zero, begins: true, TestContext.Current.CancellationToken))
        {
            Assert.Equal(1, world.Slots.InUse);
        }
        go.SetResult();
        await slow;
        world.AssertIdle();
    }

    [Fact]
    public async Task Heavy_maps_never_use_more_than_half_of_the_slots()
    {
        using var world = new World(slots: 4, rules: new MapRules { HeavyPixels = 10_000 });
        world.Source["parcels"] = Parcels(3_000);
        var (working, most) = (0, 0);
        world.Source.BeforeDecode = () =>
        {
            var now = Interlocked.Increment(ref working);
            InterlockedMax(ref most, now);
            Thread.Sleep(5);
            Interlocked.Decrement(ref working);
        };
        var maps = Enumerable.Range(0, 12).Select(_ => world.BytesAsync(Request(128, 128, _parcels))).ToArray();
        await Task.WhenAll(maps);

        Assert.Equal(2, most);
        world.AssertIdle();
    }

    [Fact]
    public async Task A_map_that_turns_out_heavy_takes_a_permit_if_one_is_free()
    {
        using var world = new World(slots: 2, rules: new MapRules { HeavyRows = 1_500 });
        world.Source["parcels"] = Parcels(4_000);
        var permits = 0;
        world.Source.BeforeDecode = () => permits = Math.Max(permits, world.Slots.HeavyInUse);

        await world.BytesAsync(Request(128, 128, _parcels));
        Assert.Equal(1, permits);

        // Not free: the map goes on without one.
        using (world.Slots.TryEnterHeavy())
        {
            await world.BytesAsync(Request(128, 128, _parcels));
        }
        world.AssertIdle();
    }

    [Fact]
    public async Task Overload_ends_with_busy_within_its_time()
    {
        var patience = TimeSpan.FromMilliseconds(300);
        using var world = new World(slots: 1, rules: new MapRules { Patience = patience });
        world.Source["parcels"] = Parcels(100);
        using (await world.Slots.RentAsync(patience, begins: true, TestContext.Current.CancellationToken))
        {
            var started = Stopwatch.StartNew();
            var maps = Enumerable.Range(0, 60).Select(_ => world.BytesAsync(Request(64, 64, _parcels))).ToArray();
            var errors = await Task.WhenAll(
                maps.Select(async map => (await Assert.ThrowsAsync<MapvoltException>(() => map)).Kind)
            );

            Assert.All(errors, kind => Assert.Equal(ErrorKind.Busy, kind));
            Assert.InRange(started.ElapsedMilliseconds, 250, 3_000);
        }
        world.AssertIdle();
        await world.BytesAsync(Request(64, 64, _parcels));
    }

    [Fact]
    public async Task A_queue_that_is_too_long_refuses_at_once()
    {
        using var slots = new CpuSlots(1);
        using var running = await slots.RentAsync(TimeSpan.Zero, begins: true, TestContext.Current.CancellationToken);
        using var stop = new CancellationTokenSource();
        var queue = Enumerable
            .Range(0, 32)
            .Select(_ => slots.RentAsync(Timeout.InfiniteTimeSpan, begins: true, stop.Token).AsTask())
            .ToArray();
        Assert.Equal(32, slots.Waiting); // none of them was refused

        var error = await Assert.ThrowsAsync<MapvoltException>(() =>
            slots.RentAsync(Timeout.InfiniteTimeSpan, begins: true, TestContext.Current.CancellationToken).AsTask()
        );
        Assert.Equal(ErrorKind.Busy, error.Kind);

        await stop.CancelAsync();
        await Task.WhenAll(queue)
            .ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        Assert.Equal(0, slots.Waiting);
    }

    /// <summary>A heavy map has no patience of its own. It may wait as long as its deadline allows.</summary>
    [Fact]
    public async Task A_heavy_map_waits_behind_others_for_its_slot()
    {
        using var world = new World(slots: 1, rules: new MapRules { HeavyPixels = 1_000 });
        world.Source["parcels"] = Parcels(100);
        var running = await RentAsync(world.Slots, TestContext.Current.CancellationToken);
        var next = RentAsync(world.Slots, TestContext.Current.CancellationToken);

        var map = world.BytesAsync(Request(64, 64, _parcels));
        Assert.True(SpinWait.SpinUntil(() => map.IsCompleted || world.Slots.Waiting == 2, 10_000));
        Assert.False(map.IsCompleted);

        running.Dispose();
        (await next).Dispose();
        await map;
        world.AssertIdle();
    }

    [Fact]
    public async Task Who_waits_without_a_limit_is_never_told_that_the_queue_for_a_permit_is_too_long()
    {
        using var slots = new CpuSlots(1);
        var running = await slots.EnterHeavyAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);
        var waiting = Enumerable
            .Range(0, 2)
            .Select(_ =>
                slots.EnterHeavyAsync(Timeout.InfiniteTimeSpan, TestContext.Current.CancellationToken).AsTask()
            )
            .ToArray();

        running.Dispose();
        (await waiting[0]).Dispose();
        (await waiting[1]).Dispose();
        Assert.Equal(0, slots.HeavyInUse);
    }

    /// <summary>The time left counts, not the whole deadline: this map has waited for its permit already.</summary>
    [Fact]
    public async Task A_heavy_map_that_cannot_get_its_slot_before_the_deadline_is_refused_at_once()
    {
        using var world = new World(slots: 1, rules: new MapRules { HeavyPixels = 1_000 });
        world.Limits = world.Limits with { Deadline = TimeSpan.FromSeconds(3) };
        world.Source["parcels"] = Parcels(100);
        using (await RentAsync(world.Slots, TestContext.Current.CancellationToken))
        {
            await Task.Delay(800, TestContext.Current.CancellationToken); // at least 50 ms in the mean of the last 16
        }
        using var running = await RentAsync(world.Slots, TestContext.Current.CancellationToken);
        using var stop = new CancellationTokenSource();
        var queue = Enumerable.Range(0, 30).Select(_ => RentAsync(world.Slots, stop.Token)).ToArray(); // 1.5 seconds
        var permit = await world.Slots.EnterHeavyAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);

        var map = world.BytesAsync(Request(64, 64, _parcels));
        await Task.Delay(1_700, TestContext.Current.CancellationToken);
        Assert.False(map.IsCompleted);
        permit.Dispose(); // at most 1.3 seconds are left
        var error = await Assert.ThrowsAsync<MapvoltException>(() => map);

        Assert.Equal("The server is busy.", error.Message); // and not the text of the deadline
        Assert.StartsWith(
            "1 maps refused as busy: slot queue 1.",
            world.Budget.Load.TakeReport(),
            StringComparison.Ordinal
        );
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(queue));
    }

    private static Task<CpuSlots.SlotRental> RentAsync(CpuSlots slots, CancellationToken ct) =>
        slots.RentAsync(TimeSpan.FromMinutes(1), begins: false, ct).AsTask();

    [Fact]
    public async Task The_state_stays_with_the_slot_and_an_old_rental_cannot_reach_it()
    {
        var slots = new CpuSlots(1);
        var first = await slots.RentAsync(TimeSpan.Zero, true, TestContext.Current.CancellationToken);
        var state = first.State(() => new MemoryStream());
        Assert.Same(state, first.State(() => new MemoryStream()));
        first.Dispose();

        using var second = await slots.RentAsync(TimeSpan.Zero, true, TestContext.Current.CancellationToken);
        first.Dispose(); // again: must not free the slot of the second
        Assert.Equal(1, slots.InUse);
        Assert.Throws<ObjectDisposedException>(() => first.State(() => new MemoryStream()));
        Assert.Same(state, second.State(() => new MemoryStream()));

        slots.Dispose();
        second.Dispose();
        Assert.False(state.CanRead); // disposed with the last rental
    }

    [Fact]
    public async Task The_gate_never_loses_or_invents_units()
    {
        var gate = new Gate(100);
        var held = 0L;
        await Parallel.ForEachAsync(Enumerable.Range(0, 20_000), Options(16), async (i, _) =>
        {
            var random = new Random(i);
            var units = random.Next(1, 60);
            using var cancel = new CancellationTokenSource();
            if (i % 5 == 0)
            {
                cancel.CancelAfter(TimeSpan.FromMicroseconds(random.Next(200)));
            }
            try
            {
                var patience = i % 3 == 0 ? TimeSpan.FromMilliseconds(1) : Timeout.InfiniteTimeSpan;
                if (await gate.TakeAsync(units, patience, cancel.Token))
                {
                    Assert.InRange(Interlocked.Add(ref held, units), 1, 100);
                    await Task.Yield();
                    Interlocked.Add(ref held, -units);
                    gate.Release(units);
                }
            }
            catch (OperationCanceledException) { }
        });
        Assert.Equal(0, gate.Used);
        Assert.Equal(0, gate.Waiting);
    }

    private static ParallelOptions Options(int parallel) =>
        new() { MaxDegreeOfParallelism = parallel, CancellationToken = TestContext.Current.CancellationToken };

    private static async Task WaitUntil(Func<bool> condition)
    {
        var limit = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(limit.Elapsed < TimeSpan.FromSeconds(10), "waited too long");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value)
        {
            Interlocked.CompareExchange(ref target, value, seen);
        }
    }
}
