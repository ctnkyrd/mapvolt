using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>The memory of pages: at the door, while they grow, and until they are sent.</summary>
public sealed class FeaturePageMemoryTests
{
    private const long Mega = 1L << 20;

    /// <summary>250 MB: 20 MB for features, so a page may have 10 MB.</summary>
    private const long Server = 250_000_000;

    private static FeatureRules First(long bytes) => new() { Patience = Long, FirstBytes = bytes };

    /// <summary>What <see cref="PageWriter"/> writes for one row without <see cref="PageWriter.Fill"/>.</summary>
    private const int OneRow = 2 + 10 + 13;

    public static readonly MatrixTheoryData<string, bool> LastBytes = new(["body", "end", "head"], [false, true]);

    /// <summary>The same answer whatever others do. With them the page has only 4 MB beside its own bytes.</summary>
    [Theory]
    [MemberData(nameof(LastBytes))]
    public async Task A_page_may_have_exactly_half_of_the_share(string lastByteIn, bool othersWork)
    {
        using var pages = new Pages(container: Server, rules: First(Mega));
        pages.Source["a"] = Points(1);
        var most = pages.Share / 2;
        using var others = othersWork ? pages.LeaveFree(most + 4 * Mega) : null;
        PageWriter Writer(int more) =>
            new()
            {
                OnBatch = body => PageWriter.Fill(body, most - OneRow + (lastByteIn == "body" ? more : 0)),
                OnEnd = end => PageWriter.Fill(end, lastByteIn == "end" ? more : 0),
                OnHead = head => PageWriter.Fill(head, lastByteIn == "head" ? more : 0),
            };

        using (var page = await pages.ReadAsync(Request(1), Writer(0)))
        {
            Assert.Equal(most, page.Length);
        }

        var error = await Assert.ThrowsAsync<MapvoltException>(() => pages.ReadAsync(Request(1), Writer(1)));
        Assert.Equal(ErrorKind.LimitReached, error.Kind);
        Assert.Equal(
            "This page needs more than 10 MB. Ask for fewer features with COUNT, or ask the operator to lower limits.page_features.",
            error.Message
        );
        others?.Dispose();
        pages.World.AssertIdle();
    }

    /// <summary>At once: nobody gives anything back here, so a page that waits would end with its deadline.</summary>
    [Theory]
    [InlineData(false)] // the writer needs 3 MB more
    [InlineData(true)] // the next rows do
    public async Task A_page_that_cannot_grow_because_of_others_is_refused(bool forRows)
    {
        using var pages = new Pages(container: Server, rules: First(Mega));
        var large = new Row(1, 0, GeometryKind.Line, new double[400_000]) { Values = ["1"] };
        pages.Source["a"] = [forRows ? large : Point(1)];
        using var others = pages.LeaveFree(2 * Mega);

        AssertRefused(await Assert.ThrowsAsync<MapvoltException>(() => pages.ReadAsync(Request(1), Writer())));

        others.Dispose();
        pages.World.AssertIdle();
        using var page = await pages.ReadAsync(Request(1), Writer());
        Assert.Equal(1, page.Returned);

        PageWriter Writer() => new() { OnBatch = body => PageWriter.Fill(body, forRows ? 0 : 3 * Mega) };
    }

    /// <summary>The largest block has 1 MB, the first one of a head 64 KB.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3_000_000)]
    public async Task A_page_that_waits_to_be_sent_holds_its_bytes_and_nothing_else(int bytes)
    {
        using var pages = new Pages(rules: First(8 * Mega));
        pages.Source["a"] = Points(1);
        var writer = new PageWriter { OnBatch = body => PageWriter.Fill(body, bytes) };

        using (var page = await pages.ReadAsync(Request(10_001), writer))
        {
            Assert.InRange(pages.Held, page.Length, page.Length + Mega + (128 << 10));
            Assert.InRange(pages.World.Budget.BytesInUse, page.Length, pages.Held);
            var slots = pages.World.Slots;
            Assert.Equal((0, 0, 0), (slots.InUse, slots.HeavyInUse, pages.Source.OpenQueries));
        }
        pages.World.AssertIdle();
    }

    [Fact]
    public async Task A_page_stops_when_its_client_leaves_and_can_be_disposed_twice()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(1);
        var writer = new PageWriter { OnBatch = body => PageWriter.Fill(body, 300_000) };
        var large = await pages.ReadAsync(Request(1), writer);
        var next = await pages.ReadAsync(Request(1));
        using var stop = new CancellationTokenSource();

        var gone = new Client { StaysFor = 1 };
        await large.CopyToAsync(gone, CancellationToken.None);
        Assert.Single(gone.Flushes);
        var cancelled = new Client { OnFlush = stop.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            large.CopyToAsync(cancelled, stop.Token).AsTask()
        );
        Assert.Single(cancelled.Flushes);

        large.Dispose();
        var held = pages.Held;
        large.Dispose();
        Assert.Equal(held, pages.Held); // that of the other page
        Assert.Equal("head 1 False\n1\nend False\n", await TextAsync(next));
        pages.World.AssertIdle();
    }

    /// <summary>
    /// 512 MiB and 4 slots. With 4 MB at the door 10 pages of 6 MB began at once, and the share of 43 MB could finish
    /// none or few of them. As many as fit begin here before the first one goes on, so nothing depends on luck.
    /// </summary>
    [Fact]
    public async Task Sixteen_clients_with_pages_of_6_MB_all_get_them()
    {
        var rules = First(8 * Mega);
        using var pages = new Pages(slots: 4, container: 512 * Mega, rules);
        pages.Source["a"] = Points(6);
        pages.Source.ChunkRows = 1;
        var together = Math.Min(16, pages.Share / rules.FirstBytes);
        pages.Source.BeforeChunk = async (_, _) =>
            await Scene.UntilAsync(() => pages.Source.Calls >= together, $"{together} pages should begin together");

        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(TwoPagesAsync)));

        Assert.Equal(32, pages.Source.Calls);
        pages.World.AssertIdle();

        async Task TwoPagesAsync()
        {
            for (var i = 0; i < 2; i++)
            {
                var writer = new PageWriter { OnBatch = body => PageWriter.Fill(body, 1_000_000) };
                using var page = await pages.ReadAsync(Request(6), writer);
                Assert.InRange(page.Length, 6_000_000, 6_001_000);
            }
        }
    }

    /// <summary>Half of the share is booked if that is less, so there is always room for two.</summary>
    [Theory]
    [InlineData(100_000_000)] // 8 MB for features: less than the first bytes
    [InlineData(150_000_000)] // 12 MB: less than twice as much
    public async Task Small_servers_give_two_small_pages_at_once(long container)
    {
        using var pages = new Pages(container: container, rules: First(8 * Mega));
        pages.Source["a"] = Points(3);
        pages.Source.BeforeChunk = async (_, _) =>
            await Scene.UntilAsync(() => pages.Source.Calls == 2, "both pages should read at once");

        var texts = await Task.WhenAll(pages.TextAsync(Request(3)), pages.TextAsync(Request(3)));

        Assert.All(texts, text => Assert.Equal("head 3 False\n1\n2\n3\nend False\n", text));
        pages.World.AssertIdle();
    }
}
