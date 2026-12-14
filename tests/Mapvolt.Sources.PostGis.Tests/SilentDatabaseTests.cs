using System.Diagnostics;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A database that hangs instead of refusing the connection. The deadline of the caller must hold in every phase of
/// a request: the proxy goes silent at the phase, the caller's token ends at the deadline, and what is measured is
/// the time from the start to the end of the call.
/// </summary>
public sealed class SilentDatabaseTests(ITestOutputHelper output)
{
    private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _margin = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A source behind a proxy. Warm: the table is known and one connection is idle in the pool.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public required StallingProxy Proxy { get; init; }
        public required PostGisSources Sources { get; init; }
        public required LayerDefinition Layer { get; init; }
        public required LayerQuery Query { get; init; }
        public TestLease Lease { get; } = new();

        public IVectorSource Source => Sources.Get("city");

        public Task<Layers.Answer> ReadAsync(CancellationToken ct) => Layers.ReadAsync(Source, [Query], Lease, ct);

        public async ValueTask DisposeAsync()
        {
            Proxy.Dispose(); // what the abandoned calls wait for ends now
            await Sources.DisposeAsync();
            var clock = Stopwatch.StartNew();
            while (Lease.Blocks > 0 && clock.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(20);
            }

            Lease.Dispose();
        }
    }

    private static async Task<Rig> StartAsync(bool warm, int maxConnections = 8)
    {
        var proxy = new StallingProxy(TestDatabase.ConnectionString());
        var sources = ReaderDatabase.Sources(
            limits: new PostGisLimits { Deadline = _deadline, MaxConnections = maxConnections },
            connection: proxy.ConnectionString
        );
        var layer = Layers.Layer("reader_tests.roads", geometry: "geom");
        LayerFacts facts;
        if (warm)
        {
            facts = await WithRetryAsync(() => sources.Get("city").InspectAsync(layer, Ct).AsTask());
        }
        else
        {
            await using var direct = ReaderDatabase.Sources();
            facts = await direct.Get("city").InspectAsync(layer, Ct);
        }

        var rig = new Rig
        {
            Proxy = proxy,
            Sources = sources,
            Layer = layer,
            Query = Layers.Query(layer, facts, Layers.Everything),
        };
        if (warm)
        {
            // Twice: the first use of a connection has a reset in front of it, and the bytes differ.
            Assert.Equal(5000, (await WithRetryAsync(() => rig.ReadAsync(Ct))).Rows);
            Assert.Equal(5000, (await WithRetryAsync(() => rig.ReadAsync(Ct))).Rows);
        }

        return rig;
    }

    /// <summary>
    /// The set-up runs with the short deadline of the test, and a machine under load may need longer to connect.
    /// What is measured starts after the set-up.
    /// </summary>
    private static async Task<T> WithRetryAsync<T>(Func<Task<T>> run)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await run();
            }
            catch (MapvoltException) when (attempt < 4)
            {
                await Task.Delay(200, Ct);
            }
        }
    }

    /// <summary>Runs the call with a token that ends at the deadline and checks how long it took to end.</summary>
    /// <param name="orBusy">
    /// The call may wait for a connection that another one still holds. That wait has the same time as the token, so
    /// either of the two may end it.
    /// </param>
    private async Task<Exception> EndsAtTheDeadlineAsync(Func<CancellationToken, Task> run, bool orBusy = false)
    {
        using var cancel = new CancellationTokenSource(_deadline);
        var clock = Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() => run(cancel.Token));
        output.WriteLine($"ended after {clock.ElapsedMilliseconds} ms, deadline {_deadline.TotalMilliseconds} ms");

        Assert.NotNull(error);
        Assert.True(
            error is OperationCanceledException or MapvoltException { Kind: ErrorKind.SourceUnavailable }
                || (orBusy && error is MapvoltException { Kind: ErrorKind.Busy }),
            error.ToString()
        );
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1), _deadline + _margin);
        return error;
    }

    [Fact]
    public async Task Opening_a_connection_ends_at_the_deadline()
    {
        await using var rig = await StartAsync(warm: false);
        rig.Proxy.Freeze();

        await EndsAtTheDeadlineAsync(rig.ReadAsync);
    }

    [Fact]
    public async Task The_lookup_of_the_table_ends_at_the_deadline()
    {
        await using var rig = await StartAsync(warm: false);
        rig.Proxy.FreezeWhenClientSends("pg_namespace");

        await EndsAtTheDeadlineAsync(rig.ReadAsync);
        Assert.True(rig.Proxy.Accepted >= 1);
    }

    [Fact]
    public async Task Executing_the_batch_ends_at_the_deadline()
    {
        await using var rig = await StartAsync(warm: true);
        rig.Proxy.FreezeWhenClientSends("ST_MakeEnvelope");

        await EndsAtTheDeadlineAsync(rig.ReadAsync);
    }

    [Fact]
    public async Task Reading_rows_ends_at_the_deadline()
    {
        await using var rig = await StartAsync(warm: true);
        rig.Proxy.FreezeAfterServerBytes(30_000);

        await EndsAtTheDeadlineAsync(rig.ReadAsync);
    }

    /// <summary>All rows are here, only the end of the answer is missing. The reader closes with the last chunk.</summary>
    [Fact]
    public async Task Closing_the_reader_ends_at_the_deadline()
    {
        await using var rig = await StartAsync(warm: true);
        var before = rig.Proxy.ServerBytes;
        Assert.Equal(5000, (await rig.ReadAsync(Ct)).Rows);
        var whole = rig.Proxy.ServerBytes - before;
        rig.Proxy.FreezeAfterServerBytes(whole - 6); // the last message is ReadyForQuery, 6 bytes

        await EndsAtTheDeadlineAsync(rig.ReadAsync);
    }

    /// <summary>The client leaves in the middle of the rows: with the token, or by stopping to read.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_client_that_leaves_does_not_wait_for_the_database(bool byToken)
    {
        await using var rig = await StartAsync(warm: true);
        using var cancel = new CancellationTokenSource(byToken ? Timeout.InfiniteTimeSpan : _deadline);
        var clock = Stopwatch.StartNew();
        var left = TimeSpan.Zero;

        var error = await Record.ExceptionAsync(async () =>
        {
            await foreach (var chunk in rig.Source.ReadAsync([rig.Query], rig.Lease, cancel.Token))
            {
                chunk.Dispose();
                rig.Proxy.Freeze();
                if (byToken)
                {
                    await cancel.CancelAsync();
                    left = clock.Elapsed;
                    continue;
                }

                break;
            }
        });

        output.WriteLine($"ended after {clock.ElapsedMilliseconds} ms, left at {left.TotalMilliseconds} ms");
        if (byToken)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(error);
            Assert.True(clock.Elapsed - left < _margin);
        }
        else
        {
            // Nobody asked for the end: the request ends with its deadline.
            Assert.Null(error);
            Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1), _deadline + _margin);
        }
    }

    /// <summary>
    /// With one connection allowed, the connection that is still closing counts. Nothing opens a second one, and the
    /// pool does not give the broken one to the next request.
    /// </summary>
    [Fact]
    public async Task A_connection_that_is_still_closing_keeps_its_place_and_does_not_come_back_broken()
    {
        await using var rig = await StartAsync(warm: true, maxConnections: 1);
        rig.Proxy.FreezeWhenClientSends("ST_MakeEnvelope");
        var accepted = rig.Proxy.Accepted;

        await EndsAtTheDeadlineAsync(rig.ReadAsync);
        await EndsAtTheDeadlineAsync(rig.ReadAsync, orBusy: true); // the place is still taken, or the proxy is silent

        // The connection of the pool, and at most one cancel request on its way. The second request found no place.
        Assert.True(rig.Proxy.Peak <= 2, $"{rig.Proxy.Peak} connections were open at the same time");
        Assert.True(rig.Proxy.Accepted <= accepted + 1, $"{rig.Proxy.Accepted - accepted} new connections");
        Assert.True(rig.Proxy.Live > 0, "the connection that was given up is closed already, with a silent database");

        rig.Proxy.Thaw();
        var clock = Stopwatch.StartNew();
        while (rig.Proxy.Live > 0)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "the connections did not close");
            await Task.Delay(20, Ct);
        }

        output.WriteLine($"all connections closed {clock.ElapsedMilliseconds} ms after the thaw");
        Assert.Equal(5000, (await rig.ReadAsync(Ct)).Rows);
        Assert.True(rig.Proxy.Accepted > accepted, "the broken connection was used again");
        Assert.True(rig.Proxy.Peak <= 2);
        Assert.Equal(0, rig.Lease.Blocks);
    }

    /// <summary>
    /// What is held for longer is bounded by the timeouts of the driver, with no help from the database. A connection
    /// from the pool starts with a reset whose answer never came, so the driver delays the cancel until its command
    /// timeout (deadline + 5 s) ends the wait, and the cancel request waits for the connection timeout (the deadline).
    /// Then the connection is closed, and its place and the memory are free.
    /// </summary>
    [Fact]
    public async Task What_is_held_after_the_deadline_is_freed_by_the_driver_without_the_database()
    {
        await using var rig = await StartAsync(warm: true, maxConnections: 1);
        rig.Proxy.FreezeWhenClientSends("ST_MakeEnvelope");

        await EndsAtTheDeadlineAsync(rig.ReadAsync);
        var clock = Stopwatch.StartNew();
        var limit = _deadline + _deadline + TimeSpan.FromSeconds(5 + 2); // the command timeout, the cancel request, a margin
        while (rig.Proxy.Live > 0 || rig.Lease.Blocks > 0)
        {
            Assert.True(clock.Elapsed < limit, "still held");
            await Task.Delay(20, Ct);
        }

        output.WriteLine($"everything was free {clock.ElapsedMilliseconds} ms after the end of the call");
        Assert.True(rig.Lease.BlocksMayStayCalled); // the step was given up
        Assert.Equal(0, rig.Lease.Rented);
        rig.Proxy.Thaw(); // new connections go through again, the place is free
        Assert.Equal(5000, (await rig.ReadAsync(Ct)).Rows);
    }

    /// <summary>
    /// The session gives a step up, and the step ends with a chunk before the session is disposed. Nobody else owns
    /// that chunk, so the disposal must return it.
    /// </summary>
    [Fact]
    public async Task A_chunk_that_comes_after_the_request_gave_up_is_returned()
    {
        var layer = Layers.Layer("reader_tests.roads", geometry: "geom");
        await using var direct = ReaderDatabase.Sources();
        var query = Layers.Query(layer, await direct.Get("city").InspectAsync(layer, Ct), Layers.Everything);
        await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
        await connection.OpenAsync(Ct);
        var table = await new Catalog(connection, Ct).FindTableAsync(layer);
        var definition = new SourceDefinition("city", "env:X", GeometryEncoding.Twkb, 1.1);
        var limits = new PostGisLimits { Deadline = _deadline };
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());

        ReadSession Session(Database database, TestLease lease, CancellationToken ct) =>
            new(
                database,
                [query],
                (_, _) => ValueTask.FromResult<MapQuery?[]>([MapQuery.Build(query, table, GeometryEncoding.Twkb)]),
                limits.MaxGeometryBytes,
                lease,
                ct
            );

        // A whole read on a new connection, to know where the end of the answer is.
        long whole;
        await using (var first = new Database(definition, _ => proxy.ConnectionString, limits))
        {
            using var lease = new TestLease();
            await using var session = Session(first, lease, Ct);
            while (await session.NextAsync() is { } chunk)
            {
                chunk.Dispose();
            }

            whole = proxy.ServerBytes;
        }

        var before = proxy.ServerBytes;
        proxy.FreezeAfterServerBytes(whole - 6); // all rows are here, only ReadyForQuery is missing
        await using var second = new Database(definition, _ => proxy.ConnectionString, limits);
        var leaseOfSecond = new TestLease();
        using var cancel = new CancellationTokenSource();
        var session2 = Session(second, leaseOfSecond, cancel.Token);
        Task<RawChunk?> reading;
        while (true)
        {
            reading = session2.NextAsync().AsTask();
            if (await Task.WhenAny(reading, Task.Delay(500, Ct)) != reading)
            {
                break; // the last step: the rows are here, the end of the answer is not
            }

            (await reading)!.Dispose();
        }

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);

        proxy.Thaw();
        await Task.Delay(1000, Ct); // the step ends now, with the last chunk, before anybody looks
        await session2.DisposeAsync();

        var clock = Stopwatch.StartNew();
        while (leaseOfSecond.Blocks > 0)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{leaseOfSecond.Blocks} blocks were not returned");
            await Task.Delay(20, Ct);
        }

        Assert.True(leaseOfSecond.BlocksMayStayCalled);
        Assert.Equal(0, leaseOfSecond.Rented);
        leaseOfSecond.Dispose();
        Assert.True(before > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_inspection_ends_at_its_deadline(bool afterOpening)
    {
        await using var rig = await StartAsync(warm: false);
        if (afterOpening)
        {
            rig.Proxy.FreezeWhenClientSends("pg_namespace");
        }
        else
        {
            rig.Proxy.Freeze();
        }

        await EndsAtTheDeadlineAsync(async ct => await rig.Source.InspectAsync(rig.Layer, ct));
    }
}
