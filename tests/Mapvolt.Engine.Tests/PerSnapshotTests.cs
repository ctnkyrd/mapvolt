using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Mapvolt.Core;

namespace Mapvolt.Engine.Tests;

/// <summary>What both protocols build once from a snapshot and share between all requests.</summary>
public sealed class PerSnapshotTests
{
    private static readonly TimeSpan _longest = TimeSpan.FromSeconds(30); // only a broken run gets there

    private sealed record Value(Snapshot Of);

    private static Snapshot Snapshot(long revision = 1) =>
        new(
            revision,
            "digest",
            new ServerSettings("Test", null, [], [], ["EPSG:3857"], null, Scene.Limits(10)),
            [],
            [],
            FrozenDictionary<string, CompiledLayer>.Empty
        );

    /// <summary>A thread of its own, because the caller may be blocked while another one builds.</summary>
    private static Task<T> OnThread<T>(Func<T> work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static Task<T> WithinAsync<T>(Task<T> task) =>
        task.WaitAsync(_longest, TestContext.Current.CancellationToken);

    [Fact]
    public void The_same_snapshot_gives_the_same_value_and_another_one_its_own()
    {
        var built = 0;
        var values = new PerSnapshot<Value>(snapshot =>
        {
            built++;
            return new Value(snapshot);
        });
        Assert.Equal(0, built); // nothing before somebody asks
        var (first, second) = (Snapshot(), Snapshot(2));

        var value = values.Get(first);
        Assert.Same(first, value.Of);
        Assert.Same(value, values.Get(first));
        Assert.Equal(1, built);

        var next = values.Get(second);
        Assert.Same(second, next.Of);
        Assert.Same(next, values.Get(second));
        Assert.Equal(2, built);
    }

    /// <summary>The revision stays the same when a layer is lost or comes back, so it must not be the key.</summary>
    [Fact]
    public void Two_snapshots_of_one_revision_have_two_values()
    {
        var values = new PerSnapshot<Value>(snapshot => new Value(snapshot));
        var full = Snapshot();
        var outage = full with { PublishedCrs = [FakeProjection.Metres] };

        foreach (var snapshot in new[] { full, outage, full })
        {
            Assert.Same(snapshot, values.Get(snapshot).Of);
        }
    }

    [Fact]
    public async Task Callers_that_come_at_the_same_time_get_one_value_that_is_built_once()
    {
        const int Callers = 16;
        var built = 0;
        var values = new PerSnapshot<Value>(snapshot =>
        {
            Interlocked.Increment(ref built);
            Thread.Sleep(100); // long enough for all the others to arrive
            return new Value(snapshot);
        });
        for (var round = 1; round <= 3; round++)
        {
            var snapshot = Snapshot(round);
            using var start = new Barrier(Callers);
            var callers = Enumerable.Range(0, Callers).Select(_ => OnThread(() => Ask(snapshot, start))).ToArray();

            var all = await WithinAsync(Task.WhenAll(callers));

            Assert.Same(snapshot, all[0].Of);
            Assert.All(all, value => Assert.Same(all[0], value));
            Assert.Equal(round, built);
        }

        Value Ask(Snapshot snapshot, Barrier start)
        {
            Assert.True(start.SignalAndWait(_longest));
            return values.Get(snapshot);
        }
    }

    /// <summary>The value of a server with many layers has some MB, and the snapshot holds all layers.</summary>
    [Fact]
    public void With_the_next_snapshot_the_old_one_and_its_value_are_let_go()
    {
        var values = new PerSnapshot<Value>(snapshot => new Value(snapshot));
        var (snapshot, value) = AskForAnOldOne(values);
        var current = Snapshot(2);

        values.Get(current);

        for (var i = 0; i < 20 && (snapshot.IsAlive || value.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.Equal((false, false), (snapshot.IsAlive, value.IsAlive));
        Assert.Same(current, values.Get(current).Of);
        GC.KeepAlive(values);

        // In a method of its own, so that no local variable of the test keeps them.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WeakReference Snapshot, WeakReference Value) AskForAnOldOne(PerSnapshot<Value> values)
        {
            var old = Snapshot();
            return (new WeakReference(old), new WeakReference(values.Get(old)));
        }
    }

    [Fact]
    public async Task An_exception_of_the_factory_reaches_the_caller_and_is_not_kept()
    {
        var built = 0;
        var error = new InvalidOperationException("not today");
        var values = new PerSnapshot<Value>(snapshot => ++built <= 2 ? throw error : new Value(snapshot));
        var snapshot = Snapshot();

        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(GetAsync));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(GetAsync));
        var value = await GetAsync();

        Assert.Same(snapshot, value.Of);
        Assert.Same(value, await GetAsync());
        Assert.Equal(3, built);

        // A lock that stays closed after the exception fails here and does not hang.
        Task<Value> GetAsync() => WithinAsync(OnThread(() => values.Get(snapshot)));
    }

    /// <summary>Who waited for the one that failed is not lost: it gets the value or the exception, and nobody hangs.</summary>
    [Fact]
    public async Task An_exception_while_others_wait_leaves_nobody_behind()
    {
        var built = 0;
        var values = new PerSnapshot<Value>(snapshot =>
        {
            var mine = Interlocked.Increment(ref built);
            Thread.Sleep(50);
            return mine == 1 ? throw new InvalidOperationException("not today") : new Value(snapshot);
        });
        var snapshot = Snapshot();

        var callers = Enumerable.Range(0, 8).Select(_ => OnThread(Ask)).ToArray();
        var all = await WithinAsync(Task.WhenAll(callers));

        Assert.Contains(null, all); // the one that built
        var value = values.Get(snapshot);
        Assert.All(all, got => Assert.True(got is null || ReferenceEquals(value, got)));
        Assert.Equal(2, built);

        Value? Ask()
        {
            try
            {
                return values.Get(snapshot);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The old value is still being built when the next snapshot becomes active. Whether the second caller waits for the
    /// first is not fixed here. But the old value, which may be ready last, must not take the place of the new one.
    /// </summary>
    [Fact]
    public async Task A_slow_factory_for_the_old_snapshot_does_not_spoil_the_new_one()
    {
        var (old, current) = (Snapshot(), Snapshot(2));
        var built = new ConcurrentQueue<Snapshot>();
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var go = new ManualResetEventSlim();
        var values = new PerSnapshot<Value>(snapshot =>
        {
            built.Enqueue(snapshot);
            if (ReferenceEquals(snapshot, old))
            {
                begun.SetResult();
                Assert.True(go.Wait(_longest));
            }
            return new Value(snapshot);
        });

        var slow = OnThread(() => values.Get(old));
        await WithinAsync(Task.WhenAny(begun.Task, slow)); // the second one only if it fails
        var fast = OnThread(() => values.Get(current));
        // Time to overtake, for an implementation in which it can.
        await Task.WhenAny(fast, Task.Delay(300, TestContext.Current.CancellationToken));
        go.Set();

        Assert.Same(old, (await WithinAsync(slow)).Of);
        var value = await WithinAsync(fast);
        Assert.Same(current, value.Of);
        Assert.Same(value, values.Get(current));
        Assert.Equal([old, current], built);
    }
}
