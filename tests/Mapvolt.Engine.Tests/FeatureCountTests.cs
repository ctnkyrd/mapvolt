using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>The number of features, and the box of a request in the system of the table.</summary>
public sealed class FeatureCountTests
{
    private const long Mega = 1L << 20;

    private static readonly CompiledLayer _layer = Layer("id");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Normal pages would not wait at all. Counts and their deadline do not care.</summary>
    private static Pages Counting(params string?[] number)
    {
        var pages = new Pages(slots: 2, rules: new FeatureRules { Patience = TimeSpan.Zero });
        pages.Source["a"] = [Point(1) with { Values = number }];
        pages.Source.BeforeDecode = () => Assert.Fail("A number has no shape to decode.");
        return pages;
    }

    private static Task<long> CountAsync(Pages pages, CancellationToken? client = null) =>
        pages.Reader.CountAsync(_layer, null, null, pages.Limits, client ?? Ct).AsTask();

    // ---- the number

    [Theory]
    [InlineData("0", 0)]
    [InlineData("3000000000", 3_000_000_000)]
    [InlineData("9223372036854775807", long.MaxValue)]
    public async Task The_number_comes_as_the_database_says(string text, long number)
    {
        using var pages = Counting(text);
        var box = new Box(1, 2, 3, 4);
        var filter = new IsNull("owner");

        Assert.Equal(number, await pages.Reader.CountAsync(_layer, box, filter, pages.Limits, Ct));

        var query = Assert.Single(pages.Source.Queries);
        Assert.Equal((QueryPurpose.Count, box, null), (query.Purpose, query.Box, query.Page));
        Assert.Same(filter, query.Filter);
        Assert.Same(_layer, query.Layer);
        pages.World.AssertIdle();
    }

    [Fact]
    public async Task The_host_needs_no_rules_of_its_own()
    {
        using var pages = Counting("5");
        var reader = new FeatureReader(pages.World, pages.World.Projection, pages.World.Budget, pages.World.Slots);

        Assert.Equal(5, await reader.CountAsync(_layer, null, null, pages.Limits, Ct));

        Assert.Equal(TimeSpan.FromSeconds(2), new FeatureRules().Patience); // as for maps
    }

    /// <summary>One row with one number, or an error. Never a guess.</summary>
    [Theory]
    [InlineData("no chunk")]
    [InlineData("no row")]
    [InlineData("two rows")]
    [InlineData("NULL")]
    [InlineData("1.5e6")]
    [InlineData("-5")]
    [InlineData(" 5")]
    [InlineData("")]
    public async Task Anything_but_one_number_is_a_broken_source(string answer)
    {
        using var pages = Counting(answer == "NULL" ? null : answer);
        pages.Source.LosesLastChunk = answer == "no chunk";
        if (answer is "no row" or "two rows")
        {
            var row = Point(1) with { Values = ["1"] };
            pages.Source["a"] = answer == "no row" ? [] : [row, row];
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => CountAsync(pages));

        Assert.IsType<InvalidOperationException>(error);
        pages.World.AssertIdle();
    }

    [Fact]
    public async Task An_error_of_the_source_comes_out_as_it_is()
    {
        using var pages = Counting("1");
        var expected = new MapvoltException(ErrorKind.SourceUnavailable, "The database does not answer.");
        pages.Source.BeforeChunk = (_, _) => throw expected;

        Assert.Same(expected, await Assert.ThrowsAnyAsync<Exception>(() => CountAsync(pages)));
        pages.World.AssertIdle();
    }

    // ---- what it needs, and how it ends

    [Fact]
    public async Task A_count_has_a_permit_and_1_MB_and_needs_no_slot()
    {
        using var pages = Counting("7");
        var slots = new[] { await pages.RentSlotAsync(), await pages.RentSlotAsync() };
        var others = pages.LeaveFree(Mega);
        var (permits, held) = (0, 0L);
        pages.Source.BeforeChunk = (_, _) =>
        {
            (permits, held) = (pages.World.Slots.HeavyInUse, pages.Share - pages.Held);
            return ValueTask.CompletedTask;
        };

        Assert.Equal(7, await CountAsync(pages));

        Assert.Equal((1, 0), (permits, held));
        others.Dispose();
        Assert.All(slots, slot => slot.Dispose());
        pages.World.AssertIdle();
    }

    /// <summary>Permit, then memory, then the query.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_count_waits_at_the_door_until_its_deadline(bool forPermit)
    {
        using var pages = Counting("7");
        var others = forPermit ? pages.World.Slots.TryEnterHeavy()! : pages.LeaveFree(Mega - 1);
        var held = pages.Held;

        var count = CountAsync(pages);

        Assert.Equal((false, 0, held), (count.IsCompleted, pages.Source.Calls, pages.Held));
        others.Dispose();
        Assert.Equal(7, await count);
        pages.World.AssertIdle();
    }

    [Theory]
    [InlineData("permit")]
    [InlineData("memory")]
    [InlineData("source")]
    public async Task Deadline_and_client_end_a_count_wherever_it_is(string stage)
    {
        using var pages = Counting("7");
        using var client = new CancellationTokenSource();
        pages.Source.BeforeChunk = async (_, ct) => await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        var others = stage switch
        {
            "permit" => pages.World.Slots.TryEnterHeavy(),
            "memory" => pages.LeaveFree(0),
            _ => null,
        };

        pages.Limits = Scene.Limits(0.1);
        var late = await Assert.ThrowsAsync<MapvoltException>(() => CountAsync(pages));
        pages.Limits = Scene.Limits(Long.TotalSeconds);
        var calls = pages.Source.Calls;
        var count = CountAsync(pages, client.Token);
        await Scene.UntilAsync(() => others is not null || pages.Source.Calls > calls, "the count should begin");
        await client.CancelAsync();
        var gone = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => count);

        Assert.Equal(ErrorKind.Busy, late.Kind);
        Assert.Equal(
            "The features were not counted within 0.1 seconds. Try again, or ask for a smaller BBOX.",
            late.Message
        );
        Assert.Equal(
            stage switch
            {
                "permit" => "heavy permit",
                "memory" => "memory at the start",
                _ => null,
            },
            late.Data["cause"]
        );
        Assert.Equal(client.Token, gone.CancellationToken);
        others?.Dispose();
        pages.World.AssertIdle();
    }

    // ---- the box

    private static Task<Box?> ToTableAsync(Pages pages, Crs from, Box box, Crs table, CancellationToken? client = null)
    {
        var layer = _layer with { Facts = _layer.Facts with { Crs = table } };
        return pages.Reader.ToTableAsync(from, box, layer, pages.Limits, client ?? Ct).AsTask();
    }

    /// <summary>No cut: rows outside the area of use are found by a box in their own numbers.</summary>
    [Fact]
    public async Task A_box_in_the_system_of_the_table_stays_as_it_is_and_needs_no_slot()
    {
        using var pages = new Pages(slots: 1, rules: new FeatureRules { Patience = TimeSpan.Zero });
        pages.World.Projection.OnTransform = _ => Assert.Fail("There is nothing to transform.");
        using var slot = await pages.RentSlotAsync();
        var box = new Box(-1e8, -1e8, 1e8, 1e8);
        var same = FakeProjection.Metres with { MetresPerUnit = 2 };

        Assert.Equal(box, await ToTableAsync(pages, same, box, FakeProjection.Metres));
    }

    /// <summary>The fake has 20,000,000 m and 200 degrees to each side.</summary>
    [Theory]
    [InlineData(-1e8, -1e8, 1e8, 1e8, -200, -200, 200, 200)]
    [InlineData(1e6, 2e6, 3e6, 4e6, 10, 20, 30, 40)] // east first, whatever the system says
    [InlineData(1e6, 2e6, 1e8, 4e6, 10, 20, 200, 40)]
    [InlineData(1e6, 2e6, 1e6, 2e6, 10, 20, 10, 20)] // a point
    [InlineData(1e6, -1e8, 1e6, 1e8, 10, -200, 10, 200)] // a line
    public async Task Another_box_is_cut_to_the_area_of_use_and_transformed(
        double minX,
        double minY,
        double maxX,
        double maxY,
        double left,
        double bottom,
        double right,
        double top
    )
    {
        using var pages = new Pages();
        pages.World.Projection.OnTransform = slot =>
        {
            slot.State(() => new MemoryStream()); // throws for a slot that was given back
            Assert.Equal(1, pages.World.Slots.InUse);
        };
        var from = FakeProjection.Metres with { NorthFirst = true };

        var box = await ToTableAsync(pages, from, new Box(minX, minY, maxX, maxY), FakeProjection.Degrees);

        Assert.Equal(new Box(left, bottom, right, top), box);
        pages.World.AssertIdle();
    }

    [Theory]
    [InlineData(2.1e7, 0, 3e7, 1)]
    [InlineData(0, -3e7, 1, -2.1e7)]
    [InlineData(2.1e7, 0, 2.1e7, 0)]
    [InlineData(double.NaN, 0, 1, 1)]
    [InlineData(0, 0, 1, double.NaN)]
    public async Task Nothing_is_left_of_a_box_outside(double minX, double minY, double maxX, double maxY)
    {
        using var pages = new Pages();

        var box = new Box(minX, minY, maxX, maxY);
        Assert.Null(await ToTableAsync(pages, FakeProjection.Metres, box, FakeProjection.Degrees));
        pages.World.AssertIdle();
    }

    [Fact]
    public async Task A_box_waits_for_its_slot_like_a_page_for_its_first()
    {
        var box = new Box(1, 1, 2, 2);
        using var hasty = new Pages(slots: 1, rules: new FeatureRules { Patience = TimeSpan.Zero });
        using (await hasty.RentSlotAsync())
        {
            AssertRefused(await Assert.ThrowsAsync<MapvoltException>(() => StartAsync(hasty, Ct)));
        }
        hasty.World.AssertIdle();

        using var pages = new Pages(slots: 1);
        using var client = new CancellationTokenSource();
        var slot = await pages.RentSlotAsync();
        var patient = StartAsync(pages, Ct);
        var leaves = StartAsync(pages, client.Token);
        await Scene.UntilAsync(() => pages.World.Slots.Waiting == 2, "both should wait");
        await client.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaves);
        Assert.Equal(client.Token, error.CancellationToken);
        pages.Limits = Scene.Limits(0.1);
        var late = await Assert.ThrowsAsync<MapvoltException>(() => StartAsync(pages, Ct));
        Assert.Equal(ErrorKind.Busy, late.Kind);
        slot.Dispose();
        Assert.NotNull(await patient);
        pages.World.AssertIdle();

        Task<Box?> StartAsync(Pages pages, CancellationToken ct) =>
            ToTableAsync(pages, FakeProjection.Metres, box, FakeProjection.Degrees, ct);
    }
}
