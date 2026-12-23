using System.Diagnostics;
using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// When nothing of a closed source uses a connection any more. A cancelled caller leaves at once, also when the database
/// is silent, but the call of the driver runs on. Whoever opens the next connections can wait for its end.
/// </summary>
public sealed class SourceEndTests
{
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(1);

    // More than any pause of a busy machine, less than the time in which the driver itself gives a silent database up.
    private static readonly TimeSpan _beforeTheDriver = TimeSpan.FromSeconds(8);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LayerQuery> QueryAsync(IVectorSource source, string table = "roads")
    {
        var layer = Layers.Layer($"reader_tests.{table}", key: ["id"], extent: new Box(0, 0, 1, 1));
        return Layers.Query(layer, await source.InspectAsync(layer, Ct), Layers.Everything);
    }

    /// <summary>The proxy sees a closed connection a moment later. The cancel request of the driver counts too.</summary>
    private static async Task NothingIsOpenAsync(StallingProxy proxy)
    {
        var clock = Stopwatch.StartNew();
        while (proxy.Live > 0)
        {
            Assert.True(clock.Elapsed < _soon, $"{proxy.Live} connections are still open.");
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>Starts work on a silent database, cancels it, and closes the sources when the caller is free.</summary>
    private static async Task CancelOnSilentDatabaseAsync(StallingProxy proxy, PostGisSources sources, string work)
    {
        var source = sources.Get("city");
        using var end = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task running;
        if (work == "read")
        {
            var query = await QueryAsync(source);
            proxy.FreezeAfterServerBytes(20_000); // in the middle of the answer
            running = Layers.ReadAsync(source, [query], ct: end.Token);
        }
        else
        {
            if (work == "inspection")
            {
                await QueryAsync(source); // so that there is an idle connection, and the question itself gets no answer
            }
            proxy.Freeze();
            running = source.InspectAsync(Layers.Layer("reader_tests.roads", key: ["id"]), end.Token).AsTask();
        }
        await Task.Delay(300, Ct);
        await end.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(_soon, Ct));
        await sources.DisposeAsync().AsTask().WaitAsync(_soon, Ct); // it does not wait for the driver
    }

    [Theory]
    [InlineData("read")]
    [InlineData("inspection")]
    [InlineData("new connection")]
    public async Task What_was_cancelled_on_a_silent_database_ends_when_the_database_answers(string work)
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        var sources = ReaderDatabase.Sources(connection: proxy.ConnectionString);
        await CancelOnSilentDatabaseAsync(proxy, sources, work);

        var ended = sources.EndedAsync();
        await Task.Delay(500, Ct);
        Assert.False(ended.IsCompleted);
        Assert.True(proxy.Live > 0);
        proxy.Thaw();

        await ended.WaitAsync(_beforeTheDriver, Ct);
        await NothingIsOpenAsync(proxy);
    }

    [Fact]
    public async Task It_also_ends_when_the_database_stays_silent()
    {
        var limits = new PostGisLimits { Deadline = TimeSpan.FromSeconds(2) };
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        var sources = ReaderDatabase.Sources(limits: limits, connection: proxy.ConnectionString);
        await CancelOnSilentDatabaseAsync(proxy, sources, "read");

        await sources.EndedAsync().WaitAsync(TimeSpan.FromSeconds(20), Ct);

        await NothingIsOpenAsync(proxy);
    }

    [Fact]
    public async Task A_read_that_still_runs_is_waited_for_and_ends_whole()
    {
        await ReaderDatabase.RunAsync(
            "CREATE OR REPLACE VIEW reader_tests.ends_later AS SELECT r.id, r.geom FROM reader_tests.roads r "
                + "WHERE r.id <> 1 OR pg_sleep(2.5) IS NOT NULL"
        );
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        var sources = ReaderDatabase.Sources(connection: proxy.ConnectionString);
        var query = await QueryAsync(sources.Get("city"), "ends_later");
        var read = Layers.ReadAsync(sources.Get("city"), [query], ct: Ct);
        await Task.Delay(200, Ct);
        await sources.DisposeAsync().AsTask().WaitAsync(_soon, Ct);

        await sources.EndedAsync().WaitAsync(_beforeTheDriver, Ct);

        await NothingIsOpenAsync(proxy);
        Assert.Equal(5000, (await read.WaitAsync(_soon, Ct)).Rows);
    }

    [Theory]
    [InlineData(false)] // nothing was ever opened
    [InlineData(true)] // the connection is idle
    public async Task Without_work_it_ends_at_once_for_everybody_who_asks(bool wasUsed)
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        var sources = ReaderDatabase.Sources(connection: proxy.ConnectionString);
        if (wasUsed)
        {
            await QueryAsync(sources.Get("city"));
        }
        await sources.DisposeAsync();

        await Task.WhenAll(sources.EndedAsync(), sources.EndedAsync()).WaitAsync(_soon, Ct);
        await sources.EndedAsync().WaitAsync(_soon, Ct);

        Assert.Equal(wasUsed, proxy.Accepted > 0);
        await NothingIsOpenAsync(proxy);
        // Waiting has taken no place away: a late question is refused as before, and not after a wait for a place.
        var late = sources.Get("city").InspectAsync(Layers.Layer("reader_tests.roads"), Ct).AsTask();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => late.WaitAsync(_soon, Ct));
        await sources.EndedAsync().WaitAsync(_soon, Ct);
    }

    [Fact]
    public async Task Before_the_disposal_it_waits_and_takes_nothing_away_from_the_reads()
    {
        var limits = new PostGisLimits { MaxConnections = 2 };
        var sources = ReaderDatabase.Sources(limits: limits);
        var ended = sources.EndedAsync();
        var query = await QueryAsync(sources.Get("city"));

        var reads = Enumerable.Range(0, 4).Select(_ => Layers.ReadAsync(sources.Get("city"), [query], ct: Ct));

        Assert.All(await Task.WhenAll(reads), read => Assert.Equal(5000, read.Rows));
        await Task.Delay(200, Ct);
        Assert.False(ended.IsCompleted); // nobody reads, but somebody could
        await sources.DisposeAsync();
        await ended.WaitAsync(_soon, Ct);
    }

    [Theory]
    [InlineData("city")]
    [InlineData("land")]
    public async Task Every_source_is_waited_for(string silent)
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        var sources = new PostGisSources(
            [
                new SourceDefinition("city", "env:city", GeometryEncoding.Twkb, 1.1),
                new SourceDefinition("land", "env:land", GeometryEncoding.Twkb, 1.1),
            ],
            name => name == $"env:{silent}" ? proxy.ConnectionString : TestDatabase.ConnectionString(),
            new ClosedFormProjection(),
            new PostGisLimits()
        );
        await QueryAsync(sources.Get("city"));
        await QueryAsync(sources.Get("land"));
        proxy.Freeze();
        using var end = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        end.CancelAfter(300);
        var question = sources.Get(silent).InspectAsync(Layers.Layer("reader_tests.roads"), end.Token).AsTask();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => question);
        await sources.DisposeAsync().AsTask().WaitAsync(_soon, Ct);

        var ended = sources.EndedAsync();
        await Task.Delay(500, Ct);
        Assert.False(ended.IsCompleted);
        proxy.Thaw();

        await ended.WaitAsync(_beforeTheDriver, Ct);
    }
}
