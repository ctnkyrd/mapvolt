using System.Globalization;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>
/// Where a page waits, for how long, and how it ends there. Patience is either zero or longer than any run, so no
/// result depends on the speed of the machine.
/// </summary>
public sealed class FeaturePageWaitTests
{
    private static readonly FeatureRules _hasty = new() { Patience = TimeSpan.Zero };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum Stage
    {
        Permit,
        Memory,
        FirstSlot,
        Chunk,
        LaterSlot,
        Batch,
    }

    public static readonly TheoryData<Stage> Stages = [.. Enum.GetValues<Stage>()];

    /// <summary>One page of five rows that comes to its stage and no further.</summary>
    private sealed class Halted(Stage stage) : IDisposable
    {
        private IDisposable? _blocker;
        private volatile bool _isInside;

        public Pages Pages { get; } = new(slots: 1);

        /// <summary>Runs when the page is in the writer.</summary>
        public Action? InBatch { get; set; }

        /// <summary>At the first two it stands when the call returns, or it has not begun.</summary>
        public bool IsThere =>
            stage switch
            {
                Stage.Permit or Stage.Memory => true,
                Stage.FirstSlot or Stage.LaterSlot => Pages.World.Slots.Waiting == 1,
                _ => _isInside,
            };

        public async Task<Task<FeaturePage>> StartAsync(CancellationToken client)
        {
            Pages.Source["a"] = Points(5);
            Pages.Source.ChunkRows = 2;
            Pages.Source.BeforeChunk = async (chunk, ct) =>
            {
                if (chunk == 1 && stage == Stage.Chunk)
                {
                    _isInside = true;
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                if (chunk == 1 && stage == Stage.LaterSlot)
                {
                    _blocker = await Pages.RentSlotAsync();
                }
            };
            _blocker = stage switch
            {
                Stage.Permit => Pages.World.Slots.TryEnterHeavy(),
                Stage.Memory => Pages.LeaveFree(0),
                Stage.FirstSlot => await Pages.RentSlotAsync(),
                _ => null,
            };
            var writer = new PageWriter
            {
                OnBatch = body =>
                {
                    _isInside = true;
                    InBatch?.Invoke();
                    for (var i = 0; stage == Stage.Batch && i < 60_000; i++)
                    {
                        body.GetSpan(1); // must throw
                        Thread.Sleep(1);
                    }
                },
            };
            return Pages.ReadAsync(Request(stage == Stage.Permit ? 10_001 : 5), writer, client);
        }

        /// <summary>Only what the test took is left until here.</summary>
        public void AssertNothingIsLeft()
        {
            Assert.True(stage > Stage.Memory || Pages.Source.Calls == 0, "It opened a query at the door.");
            _blocker?.Dispose();
            Pages.World.AssertIdle();
        }

        public void Dispose() => Pages.Dispose();
    }

    [Theory]
    [MemberData(nameof(Stages))]
    public async Task A_client_that_leaves_ends_its_page(Stage stage)
    {
        using var halted = new Halted(stage);
        using var client = new CancellationTokenSource();
        halted.InBatch = stage == Stage.Batch ? client.Cancel : null;
        var page = await halted.StartAsync(client.Token);
        await Scene.UntilAsync(() => halted.IsThere || page.IsCompleted, $"the page should come to {stage}");

        await client.CancelAsync();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => page);
        Assert.Equal(client.Token, error.CancellationToken);
        halted.AssertNothingIsLeft();
    }

    /// <summary>What fails while a page stops is of no interest to anybody.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_client_that_has_left_hears_of_no_other_error(bool beforeTheCall)
    {
        using var pages = new Pages();
        using var client = new CancellationTokenSource();
        pages.Source["a"] = Points(1);
        pages.Source.BeforeChunk = (_, _) =>
        {
            client.Cancel();
            throw new MapvoltException(ErrorKind.SourceUnavailable, "The connection is closed.");
        };
        if (beforeTheCall)
        {
            await client.CancelAsync();
        }

        var page = () => pages.ReadAsync(Request(1), client: client.Token);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(page);
        Assert.Equal(client.Token, error.CancellationToken);
        Assert.Equal(beforeTheCall ? 0 : 1, pages.Source.Calls);
        pages.World.AssertIdle();
    }

    /// <summary>A slow machine may need more time to come to the stage at all. Then the page gets more.</summary>
    [Theory]
    [MemberData(nameof(Stages))]
    public async Task The_deadline_ends_a_page_wherever_it_is(Stage stage)
    {
        var wasThere = false;
        for (var seconds = 0.05; !wasThere; seconds *= 2)
        {
            Assert.True(seconds < 60, $"The page never came to {stage}.");
            using var halted = new Halted(stage);
            halted.Pages.Limits = Scene.Limits(seconds);
            var page = await halted.StartAsync(Ct);
            while (!page.IsCompleted)
            {
                wasThere |= halted.IsThere;
                await Task.Delay(1, Ct);
            }
            wasThere |= halted.IsThere; // a page that works on this thread returns only at its end

            var error = await Assert.ThrowsAsync<MapvoltException>(() => page);
            var limit = $"The page was not finished within {seconds.ToString(CultureInfo.InvariantCulture)} seconds.";
            var text = $"{limit} Try again, or ask for fewer features with COUNT.";
            Assert.Equal((ErrorKind.Busy, text), (error.Kind, error.Message));
            var cause = stage switch
            {
                Stage.Permit => "heavy permit",
                Stage.Memory => "memory at the start",
                _ => null,
            };
            Assert.Equal(cause, error.Data["cause"]); // for the log, as for maps
            halted.AssertNothingIsLeft();
        }
    }

    // ---- slots

    [Fact]
    public async Task A_slot_is_used_for_every_piece_of_work_and_never_while_the_source_waits()
    {
        using var pages = new Pages(slots: 2);
        var slots = pages.World.Slots;
        var work = 0;
        pages.Source["a"] = Points(5);
        pages.Source.ChunkRows = 2;
        pages.Source.BeforeChunk = async (_, _) =>
            await Scene.UntilAsync(() => slots.InUse == 0, "the page should give its slot back while it waits");
        pages.Source.BeforeDecode = Work;
        pages.World.Projection.OnTransform = slot =>
        {
            slot.State(() => new MemoryStream()); // throws for a slot that was given back
            Work();
        };
        var writer = new PageWriter
        {
            OnBatch = _ => Work(),
            OnEnd = _ => Work(),
            OnHead = _ => Work(),
        };

        await pages.TextAsync(Request(5, crs: FakeProjection.Degrees), writer);

        Assert.Equal(3 * 3 + 2, work);

        void Work()
        {
            Assert.Equal(1, slots.InUse);
            work++;
        }
    }

    /// <summary>The work is paid already. Every time the page gives its slot back, 33 others are there first.</summary>
    [Fact]
    public async Task Later_slots_have_no_patience_and_no_queue_that_is_too_long()
    {
        using var pages = new Pages(slots: 1, rules: _hasty);
        var slots = pages.World.Slots;
        Task<CpuSlots.SlotRental>[]? others = null; // set by the page, taken by this test
        var waits = 0;
        pages.Source["a"] = Points(4);
        pages.Source.ChunkRows = 2;
        var writer = new PageWriter
        {
            OnBatch = _ => Volatile.Write(ref others, [.. Enumerable.Range(0, 33).Select(_ => pages.RentSlotAsync())]),
        };

        var page = pages.ReadAsync(Request(4), writer);
        for (var batch = 0; batch < 2; batch++) // before the second batch, and before the end
        {
            await Scene.UntilAsync(() => page.IsCompleted || Volatile.Read(ref others) is not null, "a batch");
            await Scene.UntilAsync(() => page.IsCompleted || slots.Waiting == 33, "the page should wait again");
            waits += page.IsCompleted ? 0 : 1;
            foreach (var other in Interlocked.Exchange(ref others, null) ?? [])
            {
                (await other).Dispose();
            }
        }

        Assert.Equal("head 4 False\n1\n2\n3\n4\nend False\n", await TextAsync(await page));
        Assert.Equal(2, waits);
        pages.World.AssertIdle();
    }

    [Theory]
    [InlineData(false)] // waits in vain
    [InlineData(true)] // is told at once that it would
    public async Task The_first_slot_is_refused(bool isLongQueue)
    {
        using var pages = new Pages(slots: 1, rules: isLongQueue ? null : _hasty);
        pages.Source["a"] = Points(1);
        var others = Enumerable.Range(0, isLongQueue ? 33 : 1).Select(_ => pages.RentSlotAsync()).ToArray();

        AssertRefused(await Assert.ThrowsAsync<MapvoltException>(() => pages.ReadAsync(Request(1))));

        foreach (var other in others)
        {
            (await other).Dispose();
        }
        pages.World.AssertIdle();
    }

    // ---- the door, and the heavy class

    [Fact]
    public async Task A_page_is_refused_at_the_door_or_waits_there_without_a_query()
    {
        using var hasty = new Pages(rules: _hasty);
        using (hasty.LeaveFree(1_000))
        {
            AssertRefused(await Assert.ThrowsAsync<MapvoltException>(() => hasty.ReadAsync(Request(1))));
        }
        Assert.Equal(0, hasty.Source.Calls);
        hasty.World.AssertIdle();

        using var patient = new Pages();
        patient.Source["a"] = Points(1);
        var others = patient.LeaveFree(1_000);
        var page = patient.ReadAsync(Request(1));
        Assert.Equal((false, 0), (page.IsCompleted, patient.Source.Calls));
        others.Dispose();
        Assert.Equal("head 1 False\n1\nend False\n", await TextAsync(await page));
    }

    /// <summary>The number does not follow the page size of the document: the work is the same.</summary>
    [Theory]
    [InlineData(10_000, 0)]
    [InlineData(10_001, 1)]
    public async Task A_page_above_10_000_features_holds_a_permit_until_it_is_finished(int count, int permits)
    {
        foreach (var pageFeatures in new[] { 100, 100_000 })
        {
            using var pages = new Pages();
            pages.Limits = pages.Limits with { PageFeatures = pageFeatures };
            pages.Source["a"] = Points(1);
            var seen = -1;
            pages.Source.BeforeDecode = () => seen = pages.World.Slots.HeavyInUse;

            using var page = await pages.ReadAsync(Request(count));

            Assert.Equal(permits, seen);
            Assert.Equal(0, pages.World.Slots.HeavyInUse); // although nobody has sent it yet
        }
    }

    [Theory]
    [InlineData(Stage.Permit)]
    [InlineData(Stage.Memory)]
    [InlineData(Stage.FirstSlot)]
    public async Task A_heavy_page_has_the_patience_of_its_deadline(Stage stage)
    {
        using var pages = new Pages(slots: 1, rules: _hasty);
        pages.Source["a"] = Points(1);
        var others = stage switch
        {
            Stage.Permit => pages.World.Slots.TryEnterHeavy()!,
            Stage.Memory => pages.LeaveFree(1_000),
            _ => await pages.RentSlotAsync(),
        };
        var held = pages.Held;

        var heavy = pages.ReadAsync(Request(10_001));

        if (stage == Stage.Permit)
        {
            Assert.Equal((0, held), (pages.Source.Calls, pages.Held)); // the permit comes before everything else
            Assert.Equal("head 1 False\n1\nend False\n", await pages.TextAsync(Request(10_000)));
        }
        if (stage == Stage.FirstSlot)
        {
            await Scene.UntilAsync(() => pages.World.Slots.Waiting == 1 || heavy.IsCompleted, "the page should wait");
        }
        Assert.False(heavy.IsCompleted);
        others.Dispose();
        Assert.Equal("head 1 False\n1\nend False\n", await TextAsync(await heavy));
        pages.World.AssertIdle();
    }
}
