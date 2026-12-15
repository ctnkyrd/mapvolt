using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>
/// Pages refused as busy are counted by cause, apart from the maps. The operator reads both in the report.
/// </summary>
public sealed class FeatureLoadTests
{
    private static readonly FeatureRules _hasty = new() { Patience = TimeSpan.Zero };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MapvoltException Refused(string cause) =>
        new(ErrorKind.Busy, "The server is busy.") { Data = { ["cause"] = cause } };

    private static string Megabytes(long bytes) => $"{bytes / 1_000_000} MB";

    [Fact]
    public async Task A_page_refused_for_memory_is_counted_once_with_the_bytes_that_pages_held()
    {
        using var pages = new Pages(rules: _hasty);
        pages.Source["a"] = Points(1);
        using var other = pages.LeaveFree(0);

        AssertRefused(await Assert.ThrowsAsync<MapvoltException>(() => pages.ReadAsync(Request(1))));

        var load = pages.World.Budget.Load;
        Assert.Equal(
            $"1 pages refused as busy: memory at the start 1. Held by pages at the last one: {Megabytes(pages.Share)}.",
            load.TakeReport()
        );
        Assert.Null(load.TakeReport()); // counted once, reported once
    }

    [Fact]
    public async Task A_page_refused_for_its_first_slot_is_counted()
    {
        using var pages = new Pages(slots: 1, rules: _hasty);
        pages.Source["a"] = Points(1);
        var other = pages.RentSlotAsync();

        AssertRefused(await Assert.ThrowsAsync<MapvoltException>(() => pages.ReadAsync(Request(1))));
        (await other).Dispose();

        var report = pages.World.Budget.Load.TakeReport();
        Assert.StartsWith("1 pages refused as busy: slot wait 1. Held by pages", report, StringComparison.Ordinal);
    }

    /// <summary>As for maps: the deadline that ends a wait at the door names what it waited for.</summary>
    [Fact]
    public async Task A_count_that_waits_for_memory_until_the_deadline_is_counted_by_its_cause()
    {
        using var pages = new Pages(rules: _hasty);
        pages.Source["a"] = Points(1);
        using var other = pages.LeaveFree(0);
        pages.Limits = Scene.Limits(0.05);

        var error = await Assert.ThrowsAsync<MapvoltException>(() =>
            pages.Reader.CountAsync(Layer("id"), null, null, pages.Limits, Ct).AsTask()
        );

        Assert.Equal(ErrorKind.Busy, error.Kind);
        var report = pages.World.Budget.Load.TakeReport();
        Assert.StartsWith("1 pages refused as busy: memory at the start 1.", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Other_errors_and_a_client_that_left_are_not_counted()
    {
        using var pages = new Pages(rules: _hasty);
        pages.Source["a"] = Points(1);
        pages.Source.BeforeChunk = (_, _) =>
            throw new MapvoltException(ErrorKind.SourceUnavailable, "The connection is closed.");
        await Assert.ThrowsAsync<MapvoltException>(() => pages.ReadAsync(Request(1)));

        using var client = new CancellationTokenSource();
        await client.CancelAsync();
        using (pages.LeaveFree(0))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                pages.ReadAsync(Request(1), client: client.Token)
            );
        }

        Assert.Null(pages.World.Budget.Load.TakeReport());
    }

    [Fact]
    public void Maps_and_pages_have_a_sentence_each_in_one_report_with_the_causes_in_order()
    {
        var load = new ServerLoad();
        load.Count(Refused("slot wait"));
        load.CountPage(Refused("slot wait"), 3_000_000);
        load.CountPage(Refused("memory at the start"), 7_000_000);
        load.CountPage(Refused("slot wait"), 5_000_000);

        Assert.Equal(
            "1 maps refused as busy: slot wait 1. Booked at the last one: Pictures 0 MB, Rows 0 MB, PolygonFills 0 MB. "
                + "3 pages refused as busy: memory at the start 1, slot wait 2. Held by pages at the last one: 5 MB.",
            load.TakeReport()
        );
        Assert.Null(load.TakeReport());
    }

    [Fact]
    public void Pages_alone_name_no_maps_and_a_page_without_cause_is_not_counted()
    {
        var load = new ServerLoad();
        load.CountPage(new MapvoltException(ErrorKind.Busy, "The page was not finished within 5 seconds."), 1);
        Assert.Null(load.TakeReport());

        load.CountPage(Refused("heavy permit"), 0);

        Assert.Equal(
            "1 pages refused as busy: heavy permit 1. Held by pages at the last one: 0 MB.",
            load.TakeReport()
        );
    }
}
