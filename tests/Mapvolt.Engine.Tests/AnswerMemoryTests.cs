using Mapvolt.Core;

namespace Mapvolt.Engine.Tests;

/// <summary>The parts that a page of features shares with a map: the bytes of the answer and the memory at the door.</summary>
public sealed class AnswerMemoryTests
{
    private const long Mega = 1L << 20;

    /// <summary>512 MiB: 42.9 MB for features.</summary>
    private const long SmallServer = 512 * Mega;

    private static readonly TimeSpan _long = TimeSpan.FromMinutes(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Write(NativeWriter writer, long bytes, int piece)
    {
        for (var left = bytes; left > 0; left -= piece)
        {
            var size = (int)Math.Min(piece, left);
            writer.GetSpan(size)[..size].Fill((byte)(writer.Length / piece));
            writer.Advance(size);
        }
    }

    // ---- the bytes

    [Theory]
    [InlineData(1, 1_000)]
    [InlineData(4_096, 21_474_836)]
    [InlineData(4_096, 64 << 10)] // the first block is full: the next byte needs another one
    [InlineData(70_000, 300_000)]
    public void An_answer_may_have_exactly_its_limit(int piece, long most)
    {
        var budget = new MemoryBudget(SmallServer);
        using (var lease = budget.TryOpen(MemoryShare.Features, 0)!)
        using (var writer = new NativeWriter(lease, Ct, most))
        {
            Write(writer, most, piece);
            Assert.Equal(most, writer.Length);

            var error = Assert.Throws<MapvoltException>(() => Write(writer, 1, 1));

            Assert.Equal(ErrorKind.LimitReached, error.Kind);
            Assert.Null(error.Data["cause"]); // nobody was refused because of others
        }
        Assert.Equal((0, 0), (budget.BytesInUse, budget.BytesHeld(MemoryShare.Features)));
    }

    [Theory]
    [InlineData(21_474_836, "21.5 MB")]
    [InlineData(4_000_000, "4 MB")]
    public void The_limit_stands_in_the_error_of_a_page(long most, string size)
    {
        var budget = new MemoryBudget(SmallServer);
        using var lease = budget.TryOpen(MemoryShare.Features, 0)!;
        using var writer = new NativeWriter(lease, Ct, most);

        var error = Assert.Throws<MapvoltException>(() => Write(writer, most + 1, 1 << 20));

        Assert.Equal(
            $"This page needs more than {size}. Ask for fewer features with COUNT, or ask the operator to lower limits.page_features.",
            error.Message
        );
    }

    /// <summary>A client is only seen to be slow between two flushes, so no flush may carry much.</summary>
    [Fact]
    public async Task An_answer_is_sent_in_order_and_in_pieces_of_32_KB()
    {
        var budget = new MemoryBudget(SmallServer);
        using var lease = budget.TryOpen(MemoryShare.Features, 0)!;
        using var writer = new NativeWriter(lease, Ct);
        Write(writer, 300_001, 1_000); // three blocks
        writer.Finish();
        var client = new Client();

        await writer.CopyToAsync(client, Ct);

        Assert.True(writer.Blocks > 1);
        Assert.Equal(300_001, client.Bytes.Length);
        for (var i = 0; i < client.Bytes.Length; i++)
        {
            if (client.Bytes[i] != (byte)(i / 1_000))
            {
                Assert.Fail($"Byte {i} is {client.Bytes[i]}.");
            }
        }
        Assert.Equal(300_001, client.Flushes.Sum()); // nothing is left without a flush
        Assert.InRange(client.Flushes.Max(), 1, 32 << 10);
    }

    [Fact]
    public async Task An_empty_answer_can_be_sent()
    {
        using var lease = new MemoryBudget(SmallServer).TryOpen(MemoryShare.Features, 0)!;
        using var writer = new NativeWriter(lease, Ct);
        writer.Finish();
        var client = new Client();

        await writer.CopyToAsync(client, Ct);

        Assert.Equal(0, client.Bytes.Length);
    }

    [Fact]
    public async Task Sending_stops_when_nobody_reads_any_more()
    {
        using var lease = new MemoryBudget(SmallServer).TryOpen(MemoryShare.Features, 0)!;
        using var writer = new NativeWriter(lease, Ct);
        Write(writer, 300_000, 1_000);
        writer.Finish();

        var left = new Client { StaysFor = 2 };
        await writer.CopyToAsync(left, Ct); // no error: nobody is there to read one
        Assert.Equal(2, left.Flushes.Count);

        var ended = new Client { CancelledAfter = 2 };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.CopyToAsync(ended, Ct).AsTask());
        Assert.Equal(2, ended.Flushes.Count);

        using var stop = new CancellationTokenSource();
        var cancelled = new Client { OnFlush = stop.Cancel };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            writer.CopyToAsync(cancelled, stop.Token).AsTask()
        );
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Single(cancelled.Flushes);
    }

    // ---- the memory at the door

    [Theory]
    [InlineData(SmallServer, 21_474_836)]
    [InlineData(1L << 30, 42_949_672)]
    [InlineData(100_000_000, 4_000_000)]
    public void A_page_may_use_half_of_its_share(long container, long most) =>
        Assert.Equal(most, new MemoryBudget(container).LargestPage);

    [Fact]
    public async Task A_page_books_its_first_bytes_in_the_share_of_features()
    {
        var budget = new MemoryBudget(SmallServer);

        var lease = await budget.OpenFeaturesAsync(3 * Mega, TimeSpan.Zero, Ct);

        Assert.NotNull(lease);
        Assert.Equal(3 * Mega, budget.BytesHeld(MemoryShare.Features));
        Assert.Equal(0, budget.BytesHeld(MemoryShare.Maps));
        Assert.All(Enum.GetValues<BookingKind>(), kind => Assert.Equal(0, budget.Load.Booked(kind))); // those of maps
        lease.Dispose();
        Assert.Equal(0, budget.BytesHeld(MemoryShare.Features));
    }

    /// <summary>The largest page still needs room for the chunk it reads.</summary>
    [Fact]
    public async Task A_page_alone_may_grow_beyond_half_of_the_share()
    {
        var budget = new MemoryBudget(SmallServer);
        using var lease = (await budget.OpenFeaturesAsync(Mega, TimeSpan.Zero, Ct))!;
        using var page = lease.Rent((int)(budget.ShareSize(MemoryShare.Features) / 2));

        Assert.True(lease.TryGrow(4 * Mega));
        await lease.GrowAsync(4 * Mega, Ct);
        lease.Rent((int)(4 * Mega)).Dispose();
    }

    /// <summary>It holds what others wait for, so it ends at once. This test would stand still otherwise.</summary>
    [Fact]
    public async Task A_page_that_works_never_waits_for_memory()
    {
        var budget = new MemoryBudget(SmallServer);
        using var lease = (await budget.OpenFeaturesAsync(Mega, TimeSpan.Zero, Ct))!;
        using var others = budget.TryOpen(MemoryShare.Features, budget.ShareSize(MemoryShare.Features) - Mega)!;

        Assert.False(lease.TryGrow(2 * Mega));
        var grow = await Assert.ThrowsAsync<MapvoltException>(() => lease.GrowAsync(2 * Mega, Ct).AsTask());
        var rent = Assert.Throws<MapvoltException>(() => lease.Rent((int)(2 * Mega)));

        Assert.All([grow, rent], error =>
            Assert.Equal((ErrorKind.Busy, true), (error.Kind, error.Data["cause"] is string))
        );
    }

    [Fact]
    public async Task A_page_waits_at_the_door_for_as_long_as_it_is_told()
    {
        var budget = new MemoryBudget(SmallServer);
        var others = budget.TryOpen(MemoryShare.Features, budget.ShareSize(MemoryShare.Features))!;

        Assert.Null(await budget.OpenFeaturesAsync(Mega, TimeSpan.Zero, Ct));
        var waits = budget.OpenFeaturesAsync(Mega, _long, Ct).AsTask();
        Assert.False(waits.IsCompleted);
        others.Dispose();

        using (var lease = await waits)
        {
            Assert.NotNull(lease);
            Assert.Equal(Mega, budget.BytesHeld(MemoryShare.Features));
        }
        Assert.Equal(0, budget.BytesHeld(MemoryShare.Features));
    }

    [Fact]
    public async Task A_client_that_leaves_at_the_door_holds_nothing()
    {
        var budget = new MemoryBudget(SmallServer);
        using var client = new CancellationTokenSource();
        var others = budget.TryOpen(MemoryShare.Features, budget.ShareSize(MemoryShare.Features))!;
        var waits = budget.OpenFeaturesAsync(Mega, _long, client.Token).AsTask();

        await client.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waits);
        others.Dispose();
        Assert.Equal(0, budget.BytesHeld(MemoryShare.Features));
    }
}
