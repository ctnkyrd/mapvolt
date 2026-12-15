using System.Diagnostics;
using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Chunks, connections, cancellation, memory and errors.</summary>
public sealed class ReadTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LayerQuery> QueryAsync(
        IVectorSource source,
        string table,
        string[]? key = null,
        Box? box = null,
        CompiledStyle? style = null,
        Box? extent = null
    )
    {
        var layer = Layers.Layer(table, key: key, extent: extent, geometry: "geom");
        return Layers.Query(layer, await source.InspectAsync(layer, Ct), box ?? Layers.Everything, style: style);
    }

    private static Task<List<long>> RunningAsync(string text) =>
        ReaderDatabase.ListAsync<long>(
            $"SELECT count(*) FROM pg_stat_activity WHERE application_name = 'mapvolt' AND state = 'active' AND query LIKE '%{text}%'"
        );

    [Fact]
    public async Task Three_layers_use_one_connection()
    {
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { MaxConnections = 8 });
        var source = sources.Get("city");
        var queries = new List<LayerQuery>();
        foreach (var view in new[] { "pid_a", "pid_b", "pid_c" })
        {
            queries.Add(await QueryAsync(source, $"reader_tests.{view}", ["id"]));
        }

        // The views give the process number of their connection as key.
        var answer = await Layers.ReadAsync(source, queries, ct: Ct);

        Assert.Equal([0, 1, 2], answer.Shapes.Select(s => s.Layer));
        Assert.Single(answer.Shapes.Select(s => (long)(ulong)(s.Key >> 64)).Distinct());
    }

    [Fact]
    public async Task Chunks_come_layer_by_layer_with_at_most_1024_rows_and_one_last()
    {
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var nowhere = new Box(-10, -10, -5, -5);
        var invisible = Layers.Style(Layers.Rule(from: 1e6));

        var answer = await Layers.ReadAsync(
            source,
            [
                await QueryAsync(source, "reader_tests.roads", style: invisible),
                await QueryAsync(source, "reader_tests.roads"),
                await QueryAsync(source, "reader_tests.roads", box: nowhere),
                await QueryAsync(source, "reader_tests.no_key"),
                await QueryAsync(source, "reader_tests.no_key", style: invisible),
            ],
            ct: Ct
        );

        Assert.Equal(
            [
                (0, 0, 0, true),
                (1, 0, 1024, false),
                (1, 1, 1024, false),
                (1, 2, 1024, false),
                (1, 3, 1024, false),
                (1, 4, 904, true),
                (2, 0, 0, true),
                (3, 0, 10, true),
                (4, 0, 0, true),
            ],
            answer.Chunks
        );
        Assert.Equal(5010, answer.Shapes.Count);
    }

    [Fact]
    public async Task A_request_without_an_active_rule_opens_no_connection()
    {
        await using var sources = ReaderDatabase.Sources();
        var query = await QueryAsync(
            sources.Get("city"),
            "reader_tests.roads",
            style: Layers.Style(Layers.Rule(from: 1e6))
        );
        await using var offline = ReaderDatabase.Sources(connection: "Host=127.0.0.1;Port=1;Username=nobody");

        var answer = await Layers.ReadAsync(offline.Get("city"), [query], ct: Ct);

        Assert.Equal([(0, 0, 0, true)], answer.Chunks);
    }

    [Fact]
    public async Task A_chunk_closes_at_1_MB_and_a_larger_geometry_is_alone()
    {
        TestDatabase.ConnectionString();
        // WKB has 16 bytes per point: 40 rows of 160 KB, one of 3.2 MB in the middle.
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.large;
            CREATE TABLE reader_tests.large (id int PRIMARY KEY, geom geometry(LineString, 3857));
            INSERT INTO reader_tests.large
              SELECT i, (SELECT ST_SetSRID(ST_MakeLine(ST_MakePoint(i + k, k * 0.1) ORDER BY k), 3857)
                         FROM generate_series(1, CASE WHEN i = 20 THEN 200000 ELSE 10000 END) k)
              FROM generate_series(1, 41) i;
            """
        );
        await using var sources = ReaderDatabase.Sources(GeometryEncoding.Wkb);
        var source = sources.Get("city");
        using var lease = new TestLease();

        var answer = await Layers.ReadAsync(source, [await QueryAsync(source, "reader_tests.large")], lease, Ct);

        Assert.Equal(41, answer.Rows);
        Assert.Equal(Enumerable.Range(1, 41).Select(i => (long)i), answer.Ids());
        Assert.All(answer.Chunks, chunk => Assert.InRange(chunk.Count, 1, 6));
        Assert.Equal(200_000, answer.Shapes.Single(s => s.Id() == 20).Parts[0][0].Length / 2);
        Assert.Contains(answer.Chunks, chunk => chunk.Count == 1);
        Assert.Equal(0, lease.Blocks);
        output.WriteLine(
            $"peak {lease.Peak / 1048576.0:F1} MB for a largest geometry of 3.1 MB, decoded while its chunk is still held"
        );

        await using var small = ReaderDatabase.Sources(
            GeometryEncoding.Wkb,
            new PostGisLimits { MaxGeometryBytes = 2_000_000, MaxConnections = 1 }
        );
        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await Layers.ReadAsync(
                small.Get("city"),
                [await QueryAsync(small.Get("city"), "reader_tests.large")],
                lease,
                Ct
            )
        );
        Assert.Equal(ErrorKind.LimitReached, error.Kind);
        Assert.Contains("one geometry has 3.1 MB, the limit is 1.9 MB", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, lease.Blocks);
        Assert.Equal(
            5000,
            (
                await Layers.ReadAsync(
                    small.Get("city"),
                    [await QueryAsync(small.Get("city"), "reader_tests.roads")],
                    ct: Ct
                )
            ).Rows
        );
    }

    [Fact]
    public async Task Sort_keys_do_not_depend_on_the_order_in_the_table()
    {
        TestDatabase.ConnectionString();
        const string rows =
            "SELECT i AS nr, 'code' || i AS code, i % 3 AS part, ST_SetSRID(ST_MakePoint(i, -i), 3857)::geometry(Point, 3857) AS geom FROM generate_series(-50, 50) i";
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.sorted_a, reader_tests.sorted_b CASCADE;
            CREATE TABLE reader_tests.sorted_a AS {rows} ORDER BY i;
            CREATE TABLE reader_tests.sorted_b AS {rows} ORDER BY i DESC;
            CREATE VIEW reader_tests.sorted_a_view AS SELECT * FROM reader_tests.sorted_a;
            CREATE VIEW reader_tests.sorted_b_view AS SELECT * FROM reader_tests.sorted_b;
            """
        );
        foreach (var key in new string[]?[] { null, ["nr"], ["code"], ["part", "code"], ["part"] })
        {
            async Task<List<(UInt128, double)>> Keys(string table)
            {
                var answer = await Layers.ReadAsync(Layers.Layer(table, key: key), box: Layers.Everything);
                return [.. answer.Shapes.Select(s => (s.Key, s.Parts[0][0][0])).Order()];
            }

            var a = await Keys("reader_tests.sorted_a_view");
            Assert.Equal(a, await Keys("reader_tests.sorted_b_view"));
            Assert.Equal(101, a.Select(item => item.Item1).Distinct().Count());
            if (key is ["nr"])
            {
                Assert.Equal(a.Select(item => item.Item2).Order(), a.Select(item => item.Item2)); // negative numbers first
            }
        }
    }

    /// <summary>The reader takes keys apart by itself. PostgreSQL tells in text what they are.</summary>
    [Fact]
    public async Task Keys_are_the_numbers_and_places_of_the_table()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.numbers;
            CREATE TABLE reader_tests.numbers (small smallint UNIQUE NOT NULL, normal int UNIQUE NOT NULL,
                                               big bigint UNIQUE NOT NULL, geom geometry(Point, 3857));
            INSERT INTO reader_tests.numbers
              SELECT (i * 65)::smallint, i * 4294967, i::bigint * 18446744073709551, ST_SetSRID(ST_MakePoint(i, 0), 3857)
              FROM generate_series(-500, 500) i;
            """
        );
        foreach (var key in new[] { "small", "normal", "big" })
        {
            var answer = await Layers.ReadAsync(
                Layers.Layer("reader_tests.numbers", key: [key]),
                box: Layers.Everything
            );
            var expected = await ReaderDatabase.ListAsync<string>($"SELECT {key}::text FROM reader_tests.numbers");
            Assert.Equal(
                expected.Select(long.Parse).Order(),
                answer.Shapes.Select(s => (long)((ulong)(s.Key >> 64) ^ (1UL << 63))).Order()
            );
        }

        var places = (await Layers.ReadAsync(Layers.Layer("reader_tests.loose"), box: Layers.Everything)).Shapes.Select(
            s => $"{(ulong)(s.Key >> 64)} ({(ulong)s.Key >> 16},{(ulong)s.Key & 0xFFFF})"
        );
        var told = await ReaderDatabase.ListAsync<string>(
            "SELECT tableoid::text || ' ' || ctid::text FROM reader_tests.loose"
        );
        Assert.Equal(told.Order(), places.Order());
    }

    [Fact]
    public async Task Tables_without_a_key_sort_by_place()
    {
        var plain = await Layers.ReadAsync(Layers.Layer("reader_tests.no_key"), box: Layers.Everything);
        var parts = await Layers.ReadAsync(Layers.Layer("reader_tests.loose"), box: Layers.Everything);

        Assert.Equal(10, plain.Shapes.Select(s => s.Key).Distinct().Count());
        Assert.Equal(20, parts.Shapes.Select(s => s.Key).Distinct().Count()); // equal places in two partitions
    }

    [Fact]
    public async Task Cancelling_a_query_that_computes_stops_it_in_the_database()
    {
        await using var sources = ReaderDatabase.Sources(
            limits: new PostGisLimits { MaxConnections = 1, Deadline = TimeSpan.FromSeconds(60) }
        );
        var source = sources.Get("city");
        var query = await QueryAsync(source, "reader_tests.slow", ["id"], extent: new Box(0, 0, 1, 1));
        using var cancel = new CancellationTokenSource();
        using var lease = new TestLease();

        var reading = Layers.ReadAsync(source, [query], lease, cancel.Token);
        await UntilAsync(async () => (await RunningAsync("\"slow\""))[0] == 1);
        var clock = Stopwatch.StartNew();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        await UntilAsync(async () => (await RunningAsync("\"slow\""))[0] == 0);

        output.WriteLine($"no query runs {clock.ElapsedMilliseconds} ms after the cancellation");
        Assert.True(clock.ElapsedMilliseconds < 1000);
        Assert.Equal(0, lease.Blocks);
        Assert.False(lease.BlocksMayStayCalled); // a database that answers is no reason to say it
        Assert.Equal(
            5000,
            (await Layers.ReadAsync(source, [await QueryAsync(source, "reader_tests.roads")], ct: Ct)).Rows
        );
    }

    /// <summary>In the middle of the rows: by the token, and by a caller that simply stops reading.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Leaving_in_the_middle_of_the_rows_stops_the_query_and_keeps_the_connection(bool byToken)
    {
        await LargeTable.CreateAsync();
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { MaxConnections = 1 });
        var source = sources.Get("city");
        var query = await QueryAsync(source, "reader_tests.many");
        using var lease = new TestLease();
        var processes = new HashSet<long>();
        for (var round = 0; round < 20; round++)
        {
            using var cancel = new CancellationTokenSource();
            var chunks = 0;
            try
            {
                await foreach (var chunk in source.ReadAsync([query, query], lease, cancel.Token))
                {
                    chunk.Dispose();
                    if (++chunks == 3)
                    {
                        if (!byToken)
                        {
                            break;
                        }

                        await cancel.CancelAsync();
                    }
                }

                Assert.False(byToken);
            }
            catch (OperationCanceledException)
            {
                Assert.True(byToken);
            }

            Assert.Equal(3, chunks);
            var clock = Stopwatch.StartNew();
            await UntilAsync(async () => (await RunningAsync("\"many\""))[0] == 0);
            Assert.True(clock.ElapsedMilliseconds < 1000);

            // The same process answers again: the connection was not thrown away.
            var pid = await Layers.ReadAsync(source, [await QueryAsync(source, "reader_tests.pid_a", ["id"])], ct: Ct);
            processes.Add(pid.Shapes[0].Id());
        }

        Assert.Single(processes);
        Assert.Equal(0, lease.Blocks);
    }

    [Fact]
    public async Task A_caller_that_waits_for_memory_holds_nothing_after_it_gives_up()
    {
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { MaxConnections = 1 });
        var source = sources.Get("city");
        var query = await QueryAsync(source, "reader_tests.roads");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var calls = 0;
        using var lease = new TestLease
        {
            OnGrow = (_, ct) => ++calls > 3 ? new ValueTask(Task.Delay(Timeout.Infinite, ct)) : default,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Layers.ReadAsync(source, [query], lease, cancel.Token)
        );

        Assert.Equal(0, lease.Blocks);
        Assert.Equal(5000, (await Layers.ReadAsync(source, [query], ct: Ct)).Rows);
    }

    /// <summary>
    /// The gate of the design: 400,000 rows that are at most 10% of their table. The planner works with a random
    /// sample, so every round takes a new one. The cost of the best plan without an index shows how near it was.
    /// </summary>
    [Fact]
    public async Task The_spatial_index_is_used_for_small_windows_and_for_400000_rows_of_4_million()
    {
        await LargeTable.CreateAsync();
        var definition = new SourceDefinition("city", "env:X", GeometryEncoding.Twkb, 1.1);
        await using var database = new Database(definition, _ => TestDatabase.ConnectionString(), new PostGisLimits());
        await using var sources = ReaderDatabase.Sources();
        for (var round = 1; round <= 3; round++)
        {
            await ReaderDatabase.RunAsync("ANALYZE reader_tests.many");
            foreach (var rows in new[] { 100, 400_000 })
            {
                var side = LargeTable.Side * Math.Sqrt((double)rows / LargeTable.Rows);
                var box = new Box(100, 100, 100 + side, 100 + side);
                var query = await QueryAsync(sources.Get("city"), "reader_tests.many", box: box);
                var plan = await PlanAsync(database, query, withIndex: true);
                var other = await PlanAsync(database, query, withIndex: false);
                var (cost, otherCost) = (TotalCost(plan), TotalCost(other));
                output.WriteLine(
                    $"round {round}, {rows} rows: {cost:F0} with the index, {otherCost:F0} without, {otherCost / cost - 1:P1} more"
                );
                output.WriteLine(string.Join('\n', plan));

                Assert.Contains(plan, line => line.Contains("many_geom_idx", StringComparison.Ordinal));
                Assert.DoesNotContain(plan, line => line.Contains("Seq Scan", StringComparison.Ordinal));
                Assert.Contains(other, line => line.Contains("Seq Scan", StringComparison.Ordinal));
                if (round == 1)
                {
                    var answer = await Layers.ReadAsync(sources.Get("city"), [query], ct: Ct);
                    Assert.InRange(answer.Rows, rows * 0.6, rows * 1.4);
                    Assert.True(answer.Rows <= LargeTable.Rows / 10, "the window is more than 10% of the table");
                }
            }
        }
    }

    /// <summary>The plan of our statement with our settings. Without the index is for comparison only.</summary>
    private static async Task<List<string>> PlanAsync(Database database, LayerQuery query, bool withIndex)
    {
        await using var lease = await database.OpenAsync(Ct); // the pool takes back what is set here
        var table = await new Tables.Catalog(lease.Connection, Ct).FindTableAsync(query.Layer.Definition);
        if (!withIndex)
        {
            await using var off = new NpgsqlCommand(
                "SET enable_indexscan = off; SET enable_bitmapscan = off",
                lease.Connection
            );
            await off.ExecuteNonQueryAsync(Ct);
        }

        var built = Queries.MapQuery.Build(query, table, GeometryEncoding.Twkb)!;
        await using var command = new NpgsqlCommand("EXPLAIN " + built.Sql, lease.Connection);
        foreach (var value in built.Values)
        {
            command.Parameters.Add(value);
        }

        var plan = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            plan.Add(reader.GetString(0));
        }

        return plan;
    }

    /// <summary>From "(cost=12.34..56.78 rows=..." in the first line.</summary>
    private static double TotalCost(List<string> plan) =>
        double.Parse(plan[0].Split("..")[1].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Connections_carry_our_settings_and_nothing_can_be_written()
    {
        var definition = new SourceDefinition("city", "env:X", GeometryEncoding.Twkb, 1.25);
        await using var database = new Database(
            definition,
            _ =>
                TestDatabase.ConnectionString()
                + ";Options=-c work_mem=5MB -c DateStyle=SQL,DMY -c TimeZone=Asia/Kolkata",
            new PostGisLimits { Deadline = TimeSpan.FromSeconds(7) }
        );
        for (var round = 0; round < 2; round++) // again after the reset of the pool
        {
            await using var lease = await database.OpenAsync(Ct);
            async Task<string> Show(string name)
            {
                await using var command = new NpgsqlCommand($"SHOW {name}", lease.Connection);
                return (string)(await command.ExecuteScalarAsync(Ct))!;
            }

            Assert.Equal("1.25", await Show("random_page_cost"));
            Assert.Equal("7s", await Show("statement_timeout"));
            Assert.Equal("mapvolt", await Show("application_name"));
            Assert.Equal("off", await Show("jit"));
            Assert.Equal("5MB", await Show("work_mem"));
            Assert.StartsWith("ISO,", await Show("DateStyle"), StringComparison.Ordinal);
            Assert.Equal("iso_8601", await Show("IntervalStyle"));
            Assert.Equal("1", await Show("extra_float_digits"));
            Assert.Equal("Asia/Kolkata", await Show("TimeZone")); // not ours: a view like "valid today" depends on it
            await using var write = new NpgsqlCommand("CREATE TABLE reader_tests.written (id int)", lease.Connection);
            var error = await Assert.ThrowsAsync<PostgresException>(() => write.ExecuteNonQueryAsync(Ct));
            Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, error.SqlState);
        }
    }

    [Fact]
    public async Task A_busy_pool_and_a_slow_statement_have_their_own_texts()
    {
        await using var sources = ReaderDatabase.Sources(
            limits: new PostGisLimits { MaxConnections = 1, Deadline = TimeSpan.FromSeconds(1) }
        );
        var source = sources.Get("city");
        var slow = await QueryAsync(source, "reader_tests.slow", ["id"], extent: new Box(0, 0, 1, 1));
        var roads = await QueryAsync(source, "reader_tests.roads");

        var error = await Assert.ThrowsAsync<MapvoltException>(() => Layers.ReadAsync(source, [slow], ct: Ct));
        Assert.Equal(ErrorKind.Busy, error.Kind);
        Assert.Contains("did not end within 1 s", error.Message, StringComparison.Ordinal);

        await using var first = source.ReadAsync([roads], new TestLease(), Ct).GetAsyncEnumerator(Ct);
        Assert.True(await first.MoveNextAsync()); // holds the only connection
        error = await Assert.ThrowsAsync<MapvoltException>(() => Layers.ReadAsync(source, [roads], ct: Ct));
        Assert.Equal(ErrorKind.Busy, error.Kind);
        first.Current.Dispose();
    }

    [Fact]
    public async Task No_text_contains_a_part_of_the_connection()
    {
        TestDatabase.ConnectionString();
        string[] secrets = ["hunter2", "spyuser", "127.0.0.1", "secretdb", "54329"];
        var good = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString());
        string[] connections =
        [
            $"Host={good.Host};Port={good.Port};Database=secretdb;Username=postgres;Password=hunter2",
            $"Host={good.Host};Port={good.Port};Database={good.Database};Username=spyuser;Password=hunter2",
            "Host=127.0.0.1;Port=1;Database=secretdb;Username=spyuser;Password=hunter2",
        ];
        foreach (var connection in connections)
        {
            await using var sources = ReaderDatabase.Sources(connection: connection);
            var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
                await sources.Get("city").InspectAsync(Layers.Layer("reader_tests.roads"), Ct)
            );

            output.WriteLine(error.Message);
            Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
            Assert.Contains("Source city", error.Message, StringComparison.Ordinal);
            Assert.NotNull(error.InnerException);
            Assert.All(secrets, secret => Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal));
        }

        foreach (
            var broken in new[]
            {
                "",
                "postgres://spyuser:hunter2@127.0.0.1/secretdb",
                "Host=x;Pasword=hunter2",
                "Port=hunter2",
            }
        )
        {
            var error = Assert.Throws<MapvoltException>(() => ReaderDatabase.Sources(connection: broken));
            output.WriteLine(error.Message);
            Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
            Assert.Contains("env:CITY_DB", error.Message, StringComparison.Ordinal);
            Assert.All(secrets, secret => Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_table_that_changed_after_the_start_gives_our_text()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            "DROP TABLE IF EXISTS reader_tests.gone; CREATE TABLE reader_tests.gone (id int PRIMARY KEY, geom geometry(Point, 3857))"
        );
        await using var sources = ReaderDatabase.Sources();
        var query = await QueryAsync(sources.Get("city"), "reader_tests.gone");
        await ReaderDatabase.RunAsync("DROP TABLE reader_tests.gone");

        var error = await Assert.ThrowsAsync<MapvoltException>(() =>
            Layers.ReadAsync(sources.Get("city"), [query], ct: Ct)
        );

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Contains("the table has changed", error.Message, StringComparison.Ordinal);
    }

    private static async Task UntilAsync(Func<Task<bool>> reached)
    {
        var clock = Stopwatch.StartNew();
        while (!await reached())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "the expected state did not come");
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>One million points, about one per square metre, in random order on disk: the worst case for the index.</summary>
    /// <summary>Points at random places in a square. Created once, dropped with the schema.</summary>
    private static class LargeTable
    {
        public const int Rows = 4_200_000; // a window of 400,000 is 9.5%
        public const double Side = 1000;

        public static async Task CreateAsync()
        {
            TestDatabase.ConnectionString();
            if ((await ReaderDatabase.ListAsync<bool>("SELECT to_regclass('reader_tests.many') IS NULL"))[0])
            {
                await ReaderDatabase.RunAsync(
                    $"""
                    SELECT setseed(0.25);
                    CREATE TABLE reader_tests.many AS
                      SELECT i AS id, ST_SetSRID(ST_MakePoint(random() * {Side}, random() * {Side}), 3857)::geometry(Point, 3857) AS geom
                      FROM generate_series(1, {Rows}) i;
                    ALTER TABLE reader_tests.many ADD PRIMARY KEY (id);
                    CREATE INDEX many_geom_idx ON reader_tests.many USING gist (geom);
                    ANALYZE reader_tests.many;
                    """
                );
            }
        }
    }
}
