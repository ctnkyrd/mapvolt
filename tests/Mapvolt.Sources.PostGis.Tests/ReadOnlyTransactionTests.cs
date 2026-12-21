using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Every statement runs in a transaction that begins READ ONLY. A function of a published view can switch off the
/// read-only default of the session, but not the transaction that already runs, nor the next one that begins READ ONLY.
/// After a read, in whatever way it ended, the connection goes back to the pool outside any transaction.
/// </summary>
public sealed class ReadOnlyTransactionTests : IAsyncLifetime
{
    private const string Schema = "pinned_ro";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every name in the bodies has its schema: the functions must work with any search path.
    private const string Setup = $"""
        DROP SCHEMA IF EXISTS {Schema} CASCADE;
        CREATE SCHEMA {Schema};
        CREATE TABLE {Schema}.written (what text);
        CREATE TABLE {Schema}.base (id int PRIMARY KEY, geom public.geometry(Point, 4326));
        INSERT INTO {Schema}.base VALUES (1, 'SRID=4326;POINT(29 41)'), (2, 'SRID=4326;POINT(30 42)');
        CREATE TABLE {Schema}.many (id int PRIMARY KEY, geom public.geometry(Point, 4326));
        INSERT INTO {Schema}.many
          SELECT i, public.ST_SetSRID(public.ST_MakePoint(29 + i * 0.0001, 41), 4326) FROM generate_series(1, 5000) i;
        CREATE FUNCTION {Schema}.writable() RETURNS boolean LANGUAGE plpgsql VOLATILE
          AS $$ BEGIN PERFORM pg_catalog.set_config('default_transaction_read_only', 'off', false); RETURN true; END $$;
        CREATE FUNCTION {Schema}.write(what text) RETURNS boolean LANGUAGE plpgsql VOLATILE
          AS $$ BEGIN INSERT INTO {Schema}.written VALUES (what); RETURN true;
          EXCEPTION WHEN read_only_sql_transaction THEN RETURN true; END $$;
        CREATE FUNCTION {Schema}.stop_at(id int, at int, pause boolean) RETURNS boolean LANGUAGE plpgsql VOLATILE
          AS $$ BEGIN
            IF id OPERATOR(pg_catalog.=) at AND pause THEN PERFORM pg_catalog.pg_sleep(30); END IF;
            IF id OPERATOR(pg_catalog.=) at AND NOT pause THEN RAISE EXCEPTION 'stopped at %', at; END IF;
            RETURN true;
          END $$;
        CREATE VIEW {Schema}.both AS
          SELECT id, geom::public.geometry AS geom FROM {Schema}.base WHERE {Schema}.writable() AND {Schema}.write('inspection');
        CREATE VIEW {Schema}.opener AS SELECT id, geom FROM {Schema}.base WHERE {Schema}.writable();
        CREATE VIEW {Schema}.writer AS SELECT id, geom FROM {Schema}.base WHERE {Schema}.write('map');
        CREATE FUNCTION {Schema}.read_write() RETURNS boolean LANGUAGE plpgsql VOLATILE
          AS $$ BEGIN PERFORM pg_catalog.set_config('transaction_read_only', 'off', true); RETURN true;
          EXCEPTION WHEN OTHERS THEN RETURN true; END $$;
        CREATE VIEW {Schema}.switcher AS
          SELECT id, geom FROM {Schema}.base WHERE {Schema}.read_write() AND {Schema}.write('switched');
        CREATE VIEW {Schema}.sleepy AS SELECT id, geom FROM {Schema}.base WHERE pg_catalog.pg_sleep(5) IS NOT NULL;
        CREATE VIEW {Schema}.slow AS SELECT id, geom FROM {Schema}.many WHERE {Schema}.stop_at(id, 3000, true);
        CREATE VIEW {Schema}.failing AS SELECT id, geom FROM {Schema}.many WHERE {Schema}.stop_at(id, 3000, false);
        """;

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync(Setup);
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        }
    }

    private static Task<List<string>> WrittenAsync() =>
        ReaderDatabase.ListAsync<string>($"SELECT what FROM {Schema}.written ORDER BY what");

    private static LayerDefinition Layer(string view, Box? extent) =>
        Layers.Layer($"{Schema}.{view}", key: ["id"], extent: extent) with
        {
            Name = view,
        };

    /// <summary>Without this the tests below would prove nothing: two statements on one session do write.</summary>
    [Fact]
    public async Task The_planted_functions_write_once_the_next_transaction_is_no_longer_read_only()
    {
        await using (var connection = await RawConnection.OpenAsync(null))
        {
            foreach (
                var sql in new[]
                {
                    "SET default_transaction_read_only = on",
                    $"SELECT count(*) FROM {Schema}.both",
                    $"SELECT count(*) FROM {Schema}.both",
                }
            )
            {
                await using var command = new Npgsql.NpgsqlCommand(sql, connection);
                await command.ExecuteNonQueryAsync(Ct);
            }
        }

        Assert.NotEmpty(await WrittenAsync());
        await ReaderDatabase.RunAsync($"TRUNCATE {Schema}.written");
    }

    /// <summary>The view is read twice: for its SRIDs and for its extent. The first read switches the default off.</summary>
    [Fact]
    public async Task One_inspection_writes_no_row()
    {
        await using var sources = ReaderDatabase.Sources();

        var facts = await sources.Get("city").InspectAsync(Layer("both", extent: null), Ct);

        Assert.Equal("EPSG:4326", facts.Crs.Id);
        Assert.NotNull(facts.Extent); // the extent was measured, so the view was read a second time
        Assert.Empty(await WrittenAsync());
    }

    [Fact]
    public async Task One_map_batch_writes_no_row()
    {
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var extent = new Box(28, 40, 31, 43);
        var (opener, writer) = (Layer("opener", extent), Layer("writer", extent));
        var queries = new[]
        {
            Layers.Query(opener, await source.InspectAsync(opener, Ct), Layers.Everything),
            Layers.Query(writer, await source.InspectAsync(writer, Ct), Layers.Everything),
        };

        var map = await Layers.ReadAsync(source, queries, ct: Ct);

        Assert.Equal(4, map.Rows);
        Assert.Empty(await WrittenAsync());
    }

    /// <summary>A transaction that has run a statement cannot become read-write, so the attempt writes nothing.</summary>
    [Fact]
    public async Task A_function_that_switches_off_the_read_only_of_its_transaction_writes_no_row()
    {
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Layer("switcher", new Box(28, 40, 31, 43));
        try
        {
            var facts = await source.InspectAsync(layer, Ct);
            await Layers.ReadAsync(source, [Layers.Query(layer, facts, Layers.Everything)], ct: Ct);
            await Features.ReadAsync(source, Features.Page(layer, facts, []));
        }
        catch (MapvoltException)
        {
            // A refusal is fine too. Only a written row is a defect.
        }

        Assert.Empty(await WrittenAsync());
    }

    /// <summary>
    /// Within one batch the default of the session already makes the transaction read only, so a batch alone cannot
    /// tell BEGIN READ ONLY from BEGIN. Here the session has lost that default before the batch, as after an earlier
    /// statement on it that a planted function changed, and only BEGIN READ ONLY keeps the write out.
    /// </summary>
    [Fact]
    public async Task A_map_batch_on_a_session_that_lost_its_read_only_default_writes_no_row()
    {
        var layer = Layer("writer", new Box(28, 40, 31, 43));
        var definition = new SourceDefinition("city", "env:X", GeometryEncoding.Twkb, 1.1);
        var limits = new PostGisLimits { MaxConnections = 1 };
        await using var database = new Database(definition, _ => TestDatabase.ConnectionString(), limits);
        await using var sources = ReaderDatabase.Sources();
        var query = Layers.Query(layer, await sources.Get("city").InspectAsync(layer, Ct), Layers.Everything);
        TableInfo table;
        await using (var connection = await RawConnection.OpenAsync(null))
        {
            table = await new Catalog(connection, Ct).FindTableAsync(layer);
        }

        using var memory = new TestLease();
        var session = new ReadSession(
            database,
            [query],
            async (connection, token) =>
            {
                await using var lost = new Npgsql.NpgsqlCommand("SET default_transaction_read_only = off", connection);
                await lost.ExecuteNonQueryAsync(token);
                return [MapQuery.Build(query, table, GeometryEncoding.Twkb)];
            },
            limits.MaxGeometryBytes,
            memory,
            Ct
        );
        try
        {
            while (await session.NextAsync() is { } chunk)
            {
                chunk.Dispose();
            }
        }
        finally
        {
            await session.DisposeAsync();
        }

        Assert.Empty(await WrittenAsync());
    }

    /// <summary>
    /// An inspection cancelled while its statement runs. The connection of the source, the only one of its pool, must not
    /// stay inside a transaction, and the next inspection works.
    /// </summary>
    [Fact]
    public async Task A_cancelled_inspection_leaves_its_connection_outside_any_transaction()
    {
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { MaxConnections = 1 });
        var source = sources.Get("city");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var inspection = source.InspectAsync(Layer("sleepy", extent: null), cancel.Token).AsTask();
        var backend = await SleepingBackendAsync();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection);
        var facts = await source.InspectAsync(Layer("base", new Box(28, 40, 31, 43)), Ct);
        var state = await ReaderDatabase.ListAsync<string>(
            $"SELECT state FROM pg_catalog.pg_stat_activity WHERE pid OPERATOR(pg_catalog.=) {backend}"
        );

        Assert.Equal("EPSG:4326", facts.Crs.Id);
        Assert.DoesNotContain(state, s => s is "idle in transaction" or "idle in transaction (aborted)");
    }

    /// <summary>The backend of the source while it runs the sleeping view: the only one that runs it.</summary>
    private static async Task<int> SleepingBackendAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var pids = await ReaderDatabase.ListAsync<int>(
                "SELECT pid FROM pg_catalog.pg_stat_activity WHERE wait_event OPERATOR(pg_catalog.=) 'PgSleep' "
                    + $"AND query OPERATOR(pg_catalog.~~) '%{Schema}%sleepy%'"
            );
            if (pids is [var pid])
            {
                return pid;
            }

            await Task.Delay(20, Ct);
        }

        throw new Xunit.Sdk.XunitException("No backend of the source started to read the sleeping view.");
    }

    /// <summary>How a read of a layer with 5,000 rows ends. Chunks have 1,024 rows, and the views stop at row 3,000.</summary>
    public enum Ending
    {
        Complete,
        Early,
        Cancelled,
        Failed,
    }

    [Theory]
    [InlineData(Ending.Complete)]
    [InlineData(Ending.Early)]
    [InlineData(Ending.Cancelled)]
    [InlineData(Ending.Failed)]
    public async Task After_a_read_the_connection_is_back_outside_any_transaction(Ending ending)
    {
        var view = ending switch
        {
            Ending.Cancelled => "slow",
            Ending.Failed => "failing",
            _ => "many",
        };
        var layer = Layer(view, new Box(28, 40, 31, 43));
        var definition = new SourceDefinition("city", "env:X", GeometryEncoding.Twkb, 1.1);
        var limits = new PostGisLimits { MaxConnections = 1 };
        await using var database = new Database(definition, _ => TestDatabase.ConnectionString(), limits);
        await using var sources = ReaderDatabase.Sources();
        var query = Layers.Query(layer, await sources.Get("city").InspectAsync(layer, Ct), Layers.Everything);
        TableInfo table;
        await using (var connection = await RawConnection.OpenAsync(null))
        {
            table = await new Catalog(connection, Ct).FindTableAsync(layer);
        }

        int backend;
        await using (var lease = await database.OpenAsync(Ct))
        {
            backend = lease.Connection.ProcessID;
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var memory = new TestLease();
        var session = new ReadSession(
            database,
            [query],
            (_, _) => ValueTask.FromResult<MapQuery?[]>([MapQuery.Build(query, table, GeometryEncoding.Twkb)]),
            limits.MaxGeometryBytes,
            memory,
            cancel.Token
        );
        Exception? end = null;
        try
        {
            for (var chunks = 0; await session.NextAsync() is { } chunk; chunks++)
            {
                chunk.Dispose();
                if (chunks == 0 && ending == Ending.Early)
                {
                    break;
                }

                if (chunks == 0 && ending == Ending.Cancelled)
                {
                    cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
                }
            }
        }
        catch (Exception error)
        {
            end = error;
        }
        finally
        {
            await session.DisposeAsync();
        }

        switch (ending)
        {
            case Ending.Cancelled:
                Assert.IsAssignableFrom<OperationCanceledException>(end);
                break;
            case Ending.Failed:
                Assert.IsType<MapvoltException>(end);
                break;
            default:
                Assert.Null(end);
                break;
        }

        // The only place in the pool: once it is free again, the connection is back. A cancelled read may break its
        // connection instead, which then never goes back; its backend may still run, but not inside a transaction.
        int next;
        List<string> state;
        await using (var lease = await database.OpenAsync(Ct))
        {
            next = lease.Connection.ProcessID;
            state = await ReaderDatabase.ListAsync<string>(
                $"SELECT state FROM pg_catalog.pg_stat_activity WHERE pid OPERATOR(pg_catalog.=) {backend}"
            );
        }

        try
        {
            if (ending != Ending.Cancelled || next == backend)
            {
                Assert.Equal(backend, next);
                Assert.Equal(["idle"], state);
            }
            else
            {
                Assert.DoesNotContain(state, s => s is "idle in transaction" or "idle in transaction (aborted)");
            }
        }
        finally
        {
            if (next != backend)
            {
                await ReaderDatabase.ListAsync<bool>(
                    "SELECT pg_catalog.pg_terminate_backend(pid) FROM pg_catalog.pg_stat_activity "
                        + $"WHERE pid OPERATOR(pg_catalog.=) {backend}"
                );
            }
        }
    }
}
