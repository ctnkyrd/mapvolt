using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>A page that ends at each of its steps, and what it says about memory and queues.</summary>
public sealed class FeaturePageEndTests
{
    public enum End
    {
        Error,
        Client,
        ClientAndError,
        Deadline,
    }

    /// <summary>The page has 3 chunks and 14 steps. Each end comes at each of them, in a page and in a heavy one.</summary>
    [Theory]
    [InlineData(End.Error)]
    [InlineData(End.Client)]
    [InlineData(End.ClientAndError)]
    [InlineData(End.Deadline)]
    public async Task Nothing_is_left_whatever_ends_a_page_at_any_step(End end)
    {
        foreach (var count in new[] { 5, 10_001 })
        {
            for (var last = 0; last < 14; last++)
            {
                using var pages = new Pages(slots: 2);
                using var client = new CancellationTokenSource();
                var mistake = new FormatException("a mistake in the code");
                var step = 0;
                var both = CancellationToken.None;
                pages.Limits = Scene.Limits(end == End.Deadline ? 0.1 : Long.TotalSeconds);
                pages.Source["a"] = Points(5);
                pages.Source.ChunkRows = 2;
                pages.Source.BeforeChunk = (_, ct) =>
                {
                    both = ct;
                    Step();
                    return ValueTask.CompletedTask;
                };
                pages.Source.BeforeDecode = Step;
                pages.World.Projection.OnTransform = _ => Step();
                var writer = new PageWriter
                {
                    OnBatch = _ => Step(),
                    OnEnd = _ => Step(),
                    OnHead = _ => Step(),
                };

                var request = Request(count, crs: FakeProjection.Degrees);
                var error = await Assert.ThrowsAnyAsync<Exception>(() =>
                    pages.ReadAsync(request, writer, client.Token)
                );

                // Nothing begins after an error. Work in a slot sees its end only when it writes.
                Assert.InRange(step, last + 1, end == End.Error ? last + 1 : last + 3);
                switch (end)
                {
                    case End.Error:
                        Assert.Same(mistake, error);
                        break;
                    case End.Deadline:
                        Assert.Equal(ErrorKind.Busy, Assert.IsType<MapvoltException>(error).Kind);
                        Assert.StartsWith("The page was not finished", error.Message, StringComparison.Ordinal);
                        break;
                    default:
                        Assert.Equal(client.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
                        break;
                }
                pages.World.AssertIdle();

                void Step()
                {
                    if (step++ != last)
                    {
                        return;
                    }
                    if (end == End.Deadline)
                    {
                        both.WaitHandle.WaitOne();
                    }
                    if (end is End.Client or End.ClientAndError)
                    {
                        client.Cancel();
                    }
                    if (end is End.Error or End.ClientAndError)
                    {
                        throw mistake;
                    }
                }
            }
        }
    }

    /// <summary>The head begins with a small block, however many blocks the rows have. Most pages are small.</summary>
    [Fact]
    public async Task A_small_page_holds_two_small_blocks()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(1);

        using var page = await pages.ReadAsync(Request(1));

        Assert.Equal(2 * (64 << 10), pages.Held);
    }

    /// <summary>Nobody else is there, so it would not help to try again.</summary>
    [Fact]
    public async Task A_row_that_does_not_fit_into_the_share_is_told_its_size()
    {
        using var pages = new Pages(container: 250_000_000);
        pages.Source["a"] = [new Row(1, 0, GeometryKind.Line, new double[1_500_000]) { Values = ["1"] }];

        var error = await pages.ErrorAsync<MapvoltException>(Request(1));

        Assert.Equal(ErrorKind.LimitReached, error.Kind);
        Assert.Equal("The request needs more memory than the limit of 20 MB. Ask for less.", error.Message);
    }

    /// <summary>A slot was held for 2 seconds, and 31 others wait: that is longer than 3 seconds.</summary>
    [Fact]
    public async Task A_heavy_page_is_refused_at_once_if_its_deadline_is_too_short_for_the_queue()
    {
        using var pages = new Pages(slots: 1);
        pages.Source["a"] = Points(1);
        pages.Limits = Scene.Limits(3);
        using (await pages.RentSlotAsync())
        {
            await Task.Delay(2_000, TestContext.Current.CancellationToken);
        }
        var others = Enumerable.Range(0, 32).Select(_ => pages.RentSlotAsync()).ToArray();

        AssertRefused(await Assert.ThrowsAsync<MapvoltException>(() => pages.ReadAsync(Request(10_001))));

        foreach (var other in others)
        {
            (await other).Dispose();
        }
        pages.World.AssertIdle();
    }
}
