using Mapvolt.Core;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>The client reads one sentence for six causes. The operator must see which one it was.</summary>
public sealed class ServerLoadTests
{
    private static readonly Rgba _red = new(200, 40, 40, 255);
    private static readonly MapRequest _small = Request(64, 64, Layer("parcels", Style(Rule(_red))));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static World Make(int slots = 4, long container = 1L << 30, MapRules? rules = null)
    {
        var patience = TimeSpan.FromMilliseconds(50);
        var world = new World(slots, container, (rules ?? MapRules.Default) with { Patience = patience });
        world.Source["parcels"] = Parcels(100);
        return world;
    }

    private static async Task RefusedAsync(World world, string cause, MapRequest request)
    {
        var error = await Assert.ThrowsAsync<MapvoltException>(() => world.BytesAsync(request));

        Assert.Equal((ErrorKind.Busy, "The server is busy."), (error.Kind, error.Message));
        var report = world.Budget.Load.TakeReport();
        Assert.StartsWith($"1 maps refused as busy: {cause} 1. Booked at", report, StringComparison.Ordinal);
        Assert.Null(world.Budget.Load.TakeReport()); // counted once, reported once
    }

    [Fact]
    public async Task The_queue_for_a_slot_is_too_long()
    {
        using var world = Make(slots: 1);
        using var running = await world.Slots.RentAsync(TimeSpan.Zero, begins: true, Ct);
        using var stop = new CancellationTokenSource();
        var queue = Enumerable
            .Range(0, 32)
            .Select(_ => world.Slots.RentAsync(Timeout.InfiniteTimeSpan, begins: false, stop.Token).AsTask())
            .ToArray();

        await RefusedAsync(world, "slot queue", _small);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(queue));
        Assert.All(queue, waiting => Assert.True(waiting.IsCanceled)); // all of them really waited
    }

    [Fact]
    public async Task No_slot_became_free()
    {
        using var world = Make(slots: 1);
        using var running = await world.Slots.RentAsync(TimeSpan.Zero, begins: true, Ct);

        await RefusedAsync(world, "slot wait", _small);
    }

    /// <summary>A map that waits in vain for its permit ends at the deadline. This one is told at once.</summary>
    [Fact]
    public async Task The_queue_for_a_heavy_permit_is_too_long()
    {
        using var world = Make(slots: 1, rules: new MapRules { HeavyPixels = 1_000 });
        world.Limits = world.Limits with { Deadline = TimeSpan.FromSeconds(1) };
        using (await world.Slots.EnterHeavyAsync(TimeSpan.Zero, Ct))
        {
            await Task.Delay(200, Ct); // at least 12 ms in the mean of the last 16
        }
        using var running = await world.Slots.EnterHeavyAsync(TimeSpan.Zero, Ct);
        using var stop = new CancellationTokenSource();
        var queue = Enumerable
            .Range(0, 100)
            .Select(_ => world.Slots.EnterHeavyAsync(TimeSpan.FromMinutes(1), stop.Token).AsTask())
            .ToArray();

        await RefusedAsync(world, "heavy permit", _small);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(queue));
        Assert.All(queue, waiting => Assert.True(waiting.IsCanceled)); // all of them really waited
    }

    [Fact]
    public async Task No_memory_for_the_picture_became_free()
    {
        using var world = Make(container: 64_000_000);
        using var other = world.Budget.TryOpen(MemoryShare.Maps, 14_000_000);

        await RefusedAsync(world, "memory at the start", _small);
    }

    [Fact]
    public async Task The_rows_found_no_more_memory()
    {
        using var world = Make(container: 64_000_000);
        world.Source["parcels"] = Parcels(240_000, extent: 100, size: 1);
        using var other = world.Budget.TryOpen(MemoryShare.Maps, 4_000_000);

        await RefusedAsync(world, "memory while growing", Request(100, 100, Layer("parcels", Style(Rule(_red)))));
    }

    [Fact]
    public async Task A_large_polygon_found_no_memory_to_be_filled()
    {
        using var world = Make(container: 100_000_000);
        world.Source["parcels"] = [FillMemoryTests.Coast(150_000)];
        using var other = world.Budget.TryOpen(MemoryShare.Maps, 12_000_000);

        await RefusedAsync(world, "memory for a polygon", Request(100, 100, Layer("parcels", Style(Rule(_red)))));
    }

    [Fact]
    public async Task Other_errors_are_not_counted()
    {
        using var world = Make();
        world.Limits = world.Limits with { LiveRows = 10 };

        await Assert.ThrowsAsync<MapvoltException>(() => world.BytesAsync(_small));

        Assert.Null(world.Budget.Load.TakeReport());
    }
}
