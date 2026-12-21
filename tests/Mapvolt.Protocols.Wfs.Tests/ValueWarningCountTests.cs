using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// The Warning counts the values and the pages of one configuration (section 10 of the specification): at the 1st,
/// 10th, 100th page and so on, with every value of those pages, whatever requests of another configuration do.
/// </summary>
public sealed class ValueWarningCountTests
{
    private const string Hostile = "x\"";

    private static TestServer StartWithFloors(params string[] floors)
    {
        var server = Start(rows: 0);
        server.Source.Rows =
        [
            .. floors.Select((value, i) => new Dictionary<string, string?> { ["id"] = $"{i + 1}", ["floors"] = value }),
        ];
        return server;
    }

    [Fact]
    public async Task Each_value_of_each_page_is_counted()
    {
        await using var server = StartWithFloors(Hostile, "7", Hostile);

        for (var page = 1; page <= 10; page++)
        {
            await PageAsync(server, Get);
        }

        Assert.Equal([("parcels", "floors", 2L, 1L), ("parcels", "floors", 20L, 10L)], WarningCounts.Of(server.Log));
    }

    /// <summary>
    /// A page of the old configuration that ends after the new one began counts for neither: the new configuration
    /// still reports its 10th page, and nothing else is reported again.
    /// </summary>
    [Fact]
    public async Task A_slow_page_of_the_old_configuration_leaves_the_counts_of_the_new_one_alone()
    {
        await using var server = StartWithFloors(Hostile);
        await PageAsync(server, Get); // old configuration, page 1
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 1;
        server.Source.BeforeRows = async ct =>
        {
            if (Interlocked.Exchange(ref first, 0) == 1)
            {
                started.SetResult();
                await release.Task.WaitAsync(ct);
            }
        };

        var slow = PageAsync(server, Get); // old configuration, page 2, held before its rows
        await started.Task;
        server.Snapshots.Current = Filters.Document with { }; // the same layers, loaded again
        for (var page = 1; page <= 3; page++)
        {
            await PageAsync(server, Get);
        }
        release.SetResult();
        await slow;
        for (var page = 4; page <= 10; page++)
        {
            await PageAsync(server, Get);
        }

        Assert.Equal(
            [("parcels", "floors", 1L, 1L), ("parcels", "floors", 1L, 1L), ("parcels", "floors", 10L, 10L)],
            WarningCounts.Of(server.Log)
        );
        ValueWarningTests.AssertNoValue(server.Log, Hostile);
    }
}
