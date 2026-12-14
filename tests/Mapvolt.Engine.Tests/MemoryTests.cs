using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Mapvolt.Core;

namespace Mapvolt.Engine.Tests;

public sealed class MemoryTests
{
    private const long Mega = 1L << 20;

    private static MemoryLease Lease(Gate share, long minimum, long limit, long room = 0, bool strict = true)
    {
        Assert.True(share.TryTake(minimum));
        return new MemoryLease(share, new NativeBufferCounter(), minimum, limit, Texts.Memory, room, strict);
    }

    [Fact]
    public void A_buffer_is_aligned_freed_once_and_unusable_afterwards()
    {
        var counter = new NativeBufferCounter();
        var buffer = new NativeBuffer(1_000, counter);
        Assert.Equal(1_000, buffer.Span.Length);
        Assert.Equal(1_000, counter.LiveBytes);
        Parallel.For(0, 8, _ => buffer.Dispose());
        Assert.Equal(0, counter.LiveBytes);
        Assert.Throws<ObjectDisposedException>(() => buffer.Span.Length);

        var empty = new NativeBuffer(0, counter);
        Assert.True(empty.Span.IsEmpty);
        empty.Dispose();
        empty.Dispose();
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeBuffer(-1, counter));
        Assert.Equal(0, counter.LiveBytes);
    }

    /// <summary>
    /// Freed blocks below the threshold of the C library stay in the container although the budget counts them as
    /// free, and under load the container was killed for that. So the block that comes with every chunk of rows must
    /// reach the threshold that the image sets.
    /// </summary>
    [Fact]
    public void The_image_returns_the_most_frequent_block_to_the_system()
    {
        var root = typeof(MemoryTests)
            .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "RepositoryRoot")
            .Value!;
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile"));
        var setting = Regex.Match(dockerfile, @"^ENV\b.*\bMALLOC_MMAP_THRESHOLD_=(\d+)", RegexOptions.Multiline);
        Assert.True(setting.Success, "The Dockerfile does not set MALLOC_MMAP_THRESHOLD_.");
        var items = WaitingLayer.PieceLength * Unsafe.SizeOf<DrawItem>();
        Assert.InRange(int.Parse(setting.Groups[1].Value, CultureInfo.InvariantCulture), 1, items);
    }

    [Fact]
    public void A_forgotten_block_is_counted()
    {
        var budget = new MemoryBudget(1L << 30);
        Forget(budget);
        for (var i = 0; i < 20 && budget.LostBlocks == 0; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.Equal(1, budget.LostBlocks);
        Assert.Equal(77, budget.BytesInUse);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Forget(MemoryBudget budget) => budget.TryOpen(MemoryShare.Maps, 1_000)!.Rent(77);
    }

    [Fact]
    public void A_lease_grows_in_steps_and_gives_back()
    {
        var share = new Gate(100 * Mega);
        var lease = Lease(share, 4 * Mega, 64 * Mega);
        Assert.True(lease.TryGrow(3 * Mega));
        Assert.Equal(4 * Mega, share.Used);

        var blocks = Enumerable.Range(0, 20).Select(_ => lease.Rent((int)Mega)).ToArray();
        Assert.Equal(20 * Mega, share.Used);
        Assert.True(lease.TryGrow(44 * Mega));
        Assert.False(lease.TryGrow(45 * Mega));

        foreach (var block in blocks)
        {
            block.Dispose();
            block.Dispose();
        }
        Assert.True(lease.TryGrow(1));
        lease.Dispose();
        lease.Dispose();
        Assert.Equal(0, share.Used);
        Assert.Throws<ObjectDisposedException>(() => lease.Rent(1));
    }

    [Fact]
    public void Closing_with_an_open_block_fails_or_keeps_its_bytes_counted()
    {
        var share = new Gate(100 * Mega);
        var strict = Lease(share, Mega, Mega);
        var block = strict.Rent(1_000);
        Assert.Throws<InvalidOperationException>(strict.Dispose);
        Assert.Equal(1_024, share.Used);
        block.Dispose();
        Assert.Equal(0, share.Used);

        var quiet = Lease(share, Mega, Mega, strict: false);
        var left = quiet.Rent(1_000);
        quiet.Dispose();
        Assert.Equal(1_024, share.Used);
        left.Span.Fill(1); // still valid
        left.Dispose();
        Assert.Equal(0, share.Used);
    }

    /// <summary>Only a source that gave up a call says so. Without it the check is as sharp as before.</summary>
    [Fact]
    public void A_source_that_left_a_call_behind_may_leave_blocks_but_nobody_else()
    {
        var share = new Gate(100 * Mega);
        var told = Lease(share, Mega, Mega);
        var block = told.Rent(1_000);
        told.BlocksMayStay();
        told.BlocksMayStay(); // also twice
        told.Dispose();
        Assert.Equal(1_024, share.Used); // counted until the block comes back
        Assert.Throws<ObjectDisposedException>(() => told.Rent(1));
        block.Dispose();
        Assert.Equal(0, share.Used); // back in the share

        var silent = Lease(share, Mega, Mega);
        var other = silent.Rent(1_000);
        Assert.Throws<InvalidOperationException>(silent.Dispose);
        other.Dispose();
        Assert.Equal(0, share.Used);

        var clean = Lease(share, Mega, Mega);
        clean.BlocksMayStay();
        clean.Dispose(); // nothing is open: no matter
        Assert.Equal(0, share.Used);
    }

    [Fact]
    public async Task Growing_waits_only_while_work_will_return_blocks()
    {
        var share = new Gate(100 * Mega);
        using var lease = Lease(share, 4 * Mega, 8 * Mega);
        var block = lease.Rent((int)(7 * Mega));

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await lease.GrowAsync(2 * Mega, TestContext.Current.CancellationToken)
        );
        Assert.Equal(ErrorKind.LimitReached, error.Kind);

        lease.WorkBegins();
        var waiting = lease.GrowAsync(2 * Mega, TestContext.Current.CancellationToken).AsTask();
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        block.Dispose();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        block = lease.Rent((int)(7 * Mega));
        waiting = lease.GrowAsync(2 * Mega, TestContext.Current.CancellationToken).AsTask();
        lease.WorkEnds(); // and nothing came back
        await Assert.ThrowsAsync<MapvoltException>(() =>
            waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
        );

        lease.WorkBegins();
        using var cancel = new CancellationTokenSource(20);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await lease.GrowAsync(2 * Mega, cancel.Token)
        );
        block.Dispose();
    }

    [Fact]
    public void Zero_bytes_are_a_block_like_any_other()
    {
        var budget = new MemoryBudget(1L << 30);
        using (var lease = budget.TryOpen(MemoryShare.Builder, 0)!)
        {
            using var block = lease.Rent(0);
            Assert.True(block.Span.IsEmpty);
        }
        Assert.Equal(0, budget.BytesHeld(MemoryShare.Builder));
        Assert.Null(budget.TryOpen(MemoryShare.Builder, budget.ShareSize(MemoryShare.Builder) + 1));
    }

    [Fact]
    public void The_limit_of_the_container_is_not_that_of_the_heap()
    {
        // Without a heap limit the runtime reports the machine; with one, its share is scaled back.
        Assert.InRange(MemoryBudget.ContainerLimit(), GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, long.MaxValue);
    }
}
