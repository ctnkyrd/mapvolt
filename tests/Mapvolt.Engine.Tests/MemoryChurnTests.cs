using Mapvolt.Core;

namespace Mapvolt.Engine.Tests;

/// <summary>Whether a request is too large is decided by its bytes, never by who else holds memory at the moment.</summary>
public sealed class MemoryChurnTests
{
    private const long Mega = 1L << 20;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_page_larger_than_its_share_is_too_large_also_beside_others()
    {
        var budget = new MemoryBudget(512 * Mega);
        var share = budget.ShareSize(MemoryShare.Features);
        using var others = budget.TryOpen(MemoryShare.Features, 4 * Mega)!;
        using var lease = (await budget.OpenFeaturesAsync(Mega, TimeSpan.Zero, Ct))!;

        var error = Assert.Throws<MapvoltException>(() => lease.Rent((int)share + 1));

        Assert.Equal(ErrorKind.LimitReached, error.Kind);
    }

    [Fact]
    public async Task A_map_larger_than_its_share_is_too_large_also_beside_others()
    {
        var budget = new MemoryBudget(512 * Mega);
        var share = budget.ShareSize(MemoryShare.Maps);
        using var others = budget.TryOpen(MemoryShare.Maps, 4 * Mega)!;
        var memory = (await budget.OpenMapAsync(100, share, Limit, TimeSpan.Zero, TimeSpan.Zero, Ct))!;

        var error = Assert.Throws<MapvoltException>(() => memory.Rows.Rent((int)share));

        Assert.Equal("too large", error.Message);
        memory.Rows.Dispose();
        memory.Pixels.Dispose();

        static MapvoltException Limit(long bytes) => new(ErrorKind.LimitReached, "too large");
    }

    /// <summary>Others come and go all the time. A page of 6 MB fits into 42.9 MB and is never told otherwise.</summary>
    [Fact]
    public async Task A_page_that_fits_is_never_too_large_while_others_come_and_go()
    {
        var budget = new MemoryBudget(512 * Mega);
        var share = budget.ShareSize(MemoryShare.Features);
        var stop = false;
        var others = Task.Run(
            () =>
            {
                while (!Volatile.Read(ref stop))
                {
                    budget.TryOpen(MemoryShare.Features, share - 4 * Mega)?.Dispose();
                }
            },
            Ct
        );
        var tooLarge = 0;
        for (var i = 0; i < 30_000; i++)
        {
            using var lease = await budget.OpenFeaturesAsync(4 * Mega, TimeSpan.FromSeconds(1), Ct);
            try
            {
                lease?.Rent((int)(6 * Mega)).Dispose();
            }
            catch (MapvoltException e) when (e.Kind == ErrorKind.LimitReached)
            {
                tooLarge++;
            }
            catch (MapvoltException e) when (e.Kind == ErrorKind.Busy) { }
        }
        Volatile.Write(ref stop, true);
        await others;

        Assert.Equal(0, tooLarge);
    }
}
