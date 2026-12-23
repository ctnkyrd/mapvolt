using System.Diagnostics;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The sources of a configuration that was replaced are closed while requests may still read from them. A read that has
/// its connection goes on to its last row; whatever comes later is refused.
/// </summary>
public sealed class SourceDisposalTests
{
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("closes_before_first", 1)] // disposed while the database works on the first row
    [InlineData("closes_between", 1001)] // disposed while the first chunk is out and the database works on
    public async Task A_running_read_ends_whole_and_its_connection_is_closed(string view, int slowRow)
    {
        await CreateViewAsync(view, $"r.id <> {slowRow} OR pg_sleep(1.5) IS NOT NULL");
        var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var query = await QueryAsync(source, view);
        var firstChunk = new TaskCompletionSource();

        var read = ReadAsync();
        var session = Assert.Single(await SessionsAsync(view, atLeast: 1));
        if (slowRow > 1)
        {
            await firstChunk.Task.WaitAsync(Ct);
        }
        Assert.False(read.IsCompleted);
        await sources.DisposeAsync().AsTask().WaitAsync(_soon, Ct); // it does not wait for the read
        Assert.False(read.IsCompleted);

        Assert.Equal(5000, await read);
        await UntilGoneAsync(session);

        async Task<int> ReadAsync()
        {
            using var lease = new TestLease();
            var rows = 0;
            await foreach (var chunk in source.ReadAsync([query], lease, Ct))
            {
                rows += chunk.Count;
                chunk.Dispose();
                firstChunk.TrySetResult();
            }
            return rows;
        }
    }

    [Fact]
    public async Task Several_running_reads_end_whole_and_the_limit_of_connections_holds()
    {
        const string View = "closes_many";
        await CreateViewAsync(View, "r.id <> 1 OR pg_sleep(1) IS NOT NULL");
        var sources = ReaderDatabase.Sources(limits: new PostGisLimits { MaxConnections = 4 });
        var source = sources.Get("city");
        var query = await QueryAsync(source, View);

        var reads = Enumerable.Range(0, 4).Select(_ => Layers.ReadAsync(source, [query], ct: Ct)).ToArray();
        var sessions = await SessionsAsync(View, atLeast: 4);
        await sources.DisposeAsync();

        Assert.All(await Task.WhenAll(reads), answer => Assert.Equal(5000, answer.Rows));
        Assert.Equal(4, sessions.Length);
        await UntilGoneAsync(sessions);
    }

    [Fact]
    public async Task A_read_that_begins_after_the_disposal_fails_at_once_and_holds_nothing()
    {
        var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var query = await QueryAsync(source, "roads");
        await sources.DisposeAsync();
        using var lease = new TestLease();
        var clock = Stopwatch.StartNew();

        for (var i = 0; i < 40; i++) // more than there are connections: a refused read gives its place back
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => Layers.ReadAsync(source, [query], lease, Ct));
        }

        Assert.True(clock.Elapsed < _soon, $"The reads were refused after {clock.Elapsed}.");
        Assert.Equal(0, lease.Blocks);
        await sources.DisposeAsync(); // a second time does no harm
    }

    [Fact]
    public async Task A_silent_database_does_not_hold_up_the_disposal()
    {
        // The driver gives up its connection at the deadline too, with another error. So the callers leave long before it:
        // whatever ends within the limit has not waited for the database.
        var deadline = TimeSpan.FromSeconds(30);
        var limit = TimeSpan.FromSeconds(10);
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        var sources = ReaderDatabase.Sources(
            limits: new PostGisLimits { Deadline = deadline },
            connection: proxy.ConnectionString
        );
        var source = sources.Get("city");
        var query = await QueryAsync(source, "roads");
        // Two more connections, so that one is idle, one reads and one is being opened when the database goes silent.
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Layers.ReadAsync(source, [query], ct: Ct)));
        using var lease = new TestLease();
        using var end = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var accepted = proxy.Accepted;
        proxy.Freeze();
        var reads = Enumerable
            .Range(0, accepted + 1)
            .Select(_ => Layers.ReadAsync(source, [query], lease, end.Token))
            .ToArray();
        while (proxy.Accepted == accepted)
        {
            await Task.Delay(10, Ct);
        }

        await sources.DisposeAsync().AsTask().WaitAsync(limit, Ct);

        Assert.All(reads, read => Assert.False(read.IsCompleted));
        await end.CancelAsync();
        foreach (var read in reads)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(limit, Ct));
        }
        proxy.Dispose(); // the steps that were given up end now
        await UntilAsync(() => Task.FromResult(lease.Blocks == 0), "the blocks of the abandoned reads came back");
    }

    private static Task CreateViewAsync(string name, string condition) =>
        ReaderDatabase.RunAsync(
            $"CREATE OR REPLACE VIEW reader_tests.{name} AS SELECT r.id, r.geom FROM reader_tests.roads r WHERE {condition}"
        );

    private static async Task<LayerQuery> QueryAsync(IVectorSource source, string table)
    {
        var layer = Layers.Layer($"reader_tests.{table}", key: ["id"], extent: new Box(0, 0, 1, 1));
        return Layers.Query(layer, await source.InspectAsync(layer, Ct), Layers.Everything);
    }

    /// <summary>The sessions of the server whose statement reads this view, as soon as there are enough.</summary>
    private static async Task<int[]> SessionsAsync(string view, int atLeast)
    {
        int[] found = [];
        await UntilAsync(
            async () =>
                (
                    found = [
                        .. await ReaderDatabase.ListAsync<int>(
                            "SELECT pid FROM pg_stat_activity WHERE pid <> pg_backend_pid() AND state = 'active' "
                                + $"AND query LIKE '%{view}%'"
                        ),
                    ]
                ).Length >= atLeast,
            $"{atLeast} sessions read {view}"
        );
        return found;
    }

    private static Task UntilGoneAsync(params int[] sessions) =>
        UntilAsync(
            async () =>
                (
                    await ReaderDatabase.ListAsync<long>(
                        $"SELECT count(*) FROM pg_stat_activity WHERE pid IN ({string.Join(',', sessions)})"
                    )
                )[0] == 0,
            "the sessions were closed"
        );

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(clock.Elapsed < _soon, $"Not within {_soon.TotalSeconds} s: {what}.");
            await Task.Delay(20, Ct);
        }
    }
}
