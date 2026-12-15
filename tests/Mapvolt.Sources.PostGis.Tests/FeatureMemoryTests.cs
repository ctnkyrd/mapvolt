using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Who holds the memory of long texts, and how much of it: at the limit, and with a database that goes silent.</summary>
public sealed class FeatureMemoryTests(ITestOutputHelper output)
{
    private const int Megabyte = 1024 * 1024;
    private const int Rows = 120;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Row i has this many times the letter of i. Some are longer than a chunk, some are empty.</summary>
    private static int LengthOf(int id) =>
        id % 37 == 0 ? 3_000_000 + id
        : id % 11 == 0 ? 300_000 + id
        : id % 7 == 0 ? 0
        : id * 11 % 900;

    private static byte LetterOf(int id) => (byte)('a' + (id % 26));

    private static async Task<LayerDefinition> CreateLongTextsAsync()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            CREATE TABLE IF NOT EXISTS reader_tests.long_texts (id int PRIMARY KEY, note text, name text, geom geometry(LineString, 3857));
            ALTER TABLE reader_tests.long_texts ALTER COLUMN note SET STORAGE EXTERNAL;
            INSERT INTO reader_tests.long_texts
              SELECT i, repeat(chr(97 + i % 26), CASE WHEN i % 37 = 0 THEN 3000000 + i WHEN i % 11 = 0 THEN 300000 + i
                                                      WHEN i % 7 = 0 THEN 0 ELSE i * 11 % 900 END),
                     CASE WHEN i % 3 > 0 THEN 'n' || i END,
                     CASE WHEN i % 5 > 0 THEN ST_SetSRID(ST_MakeLine(ST_MakePoint(i, 0), ST_MakePoint(i, 9)), 3857) END
              FROM generate_series(1, {Rows}) i ON CONFLICT DO NOTHING;
            ANALYZE reader_tests.long_texts;
            """
        );
        return Layers.Layer("reader_tests.long_texts");
    }

    /// <summary>Compares every row of the chunks, which come one after the other. Returns the number of rows.</summary>
    private static int Check(IEnumerable<RawChunk> chunks, Action<string> mistake)
    {
        var id = 0;
        foreach (var chunk in chunks)
        {
            for (var row = 0; row < chunk.Count; row++)
            {
                id++;
                var hasKey = chunk.TryValue(row, 0, out var key);
                if (!hasKey || Encoding.ASCII.GetString(key) != id.ToString(CultureInfo.InvariantCulture))
                {
                    mistake($"the key of row {id} is wrong");
                }

                var hasNote = chunk.TryValue(row, 1, out var note);
                if (!hasNote || note.Length != LengthOf(id) || note.ContainsAnyExcept(LetterOf(id)))
                {
                    mistake($"the text of row {id} is wrong");
                }

                if (chunk.TryValue(row, 2, out _) != id % 3 > 0)
                {
                    mistake($"the NULL of row {id} is wrong");
                }
            }
        }

        return id;
    }

    private static async Task WaitForBlocksAsync(AuditedLease lease)
    {
        var clock = Stopwatch.StartNew();
        while (lease.Blocks > 0 && clock.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>
    /// A chunk holds three of these rows. The fourth is read, does not fit any more and begins the next one: with its own
    /// shape, its own values, and the mark of a surface where it has one. Two rows have a shape that is larger than a
    /// chunk and stand alone.
    /// </summary>
    [Fact]
    public async Task A_row_that_begins_the_next_chunk_keeps_its_shape_and_its_values()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.waiting;
            CREATE TABLE reader_tests.waiting (id int PRIMARY KEY, note text, name text, geom geometry(Geometry, 3857));
            INSERT INTO reader_tests.waiting
              SELECT i, repeat(chr(96 + i), 300000), 'n' || i, ST_SetSRID(CASE
                WHEN i IN (9, 20) THEN (SELECT ST_MakeLine(array_agg(ST_MakePoint(x, i) ORDER BY x)) FROM generate_series(1, 100000) x)
                WHEN i % 4 = 1 THEN 'TRIANGLE((0 0, 1 1, 1 0, 0 0))'::geometry
                WHEN i % 4 = 2 THEN ST_MakePoint(i, -i)
                WHEN i % 4 = 3 THEN ST_MakeLine(ST_MakePoint(i, 0), ST_MakePoint(i, 9)) END, 3857)
              FROM generate_series(1, 26) i;
            """
        );

        var answer = await Features.ReadAsync(Layers.Layer("reader_tests.waiting"), ["note", "name"]);

        Assert.Equal(26, answer.Rows.Count);
        Assert.InRange(answer.Chunks.Count(chunk => chunk.Count > 1), 5, 9);
        for (var i = 1; i <= 26; i++)
        {
            var row = answer.Rows[i - 1];
            Assert.Equal([$"{i}", $"n{i}"], [row.Values[0], row.Values[2]]);
            Assert.True(row.Values[1] == new string((char)(96 + i), 300_000), $"text of row {i}");
            if (i is 9 or 20)
            {
                Assert.Equal([GeometryKind.Line], row.Kinds);
                Assert.Equal(200_000, row.Xy.Length);
                Assert.Equal([1, i, 100_000, i], [row.Xy[0], row.Xy[1], row.Xy[^2], row.Xy[^1]]);
                continue;
            }

            var (kinds, xy) = (i % 4) switch
            {
                1 => (Array.Empty<GeometryKind>(), Array.Empty<double>()), // skipped
                2 => ([GeometryKind.Point], [i, -i]),
                3 => ([GeometryKind.Line], [i, 0, i, 9]),
                _ => ([GeometryKind.Empty], []),
            };
            Assert.Equal(kinds, row.Kinds);
            Assert.Equal(xy, row.Xy);
        }
    }

    /// <summary>
    /// Growing copies the row, so for a moment it exists twice. It must not take three times the row: then a row of 15 MB
    /// is refused in a share of 41 MB, and only because a short value stands behind the long one and not before it. Where
    /// nothing grows behind it, a large row is given away and not copied.
    /// </summary>
    [Theory]
    [InlineData("note", "name", 25)]
    [InlineData("name", "note", 12)]
    public async Task A_short_value_beside_a_long_one_does_not_triple_the_memory(string first, string second, int limit)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.one_long;
            CREATE TABLE reader_tests.one_long (id int PRIMARY KEY, note text, name text, geom geometry(Point, 3857));
            INSERT INTO reader_tests.one_long VALUES (1, repeat('x', {10 * Megabyte}), 'short', NULL);
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Layers.Layer("reader_tests.one_long");
        var query = Features.Page(layer, await source.InspectAsync(layer, Ct), [first, second]);
        using var lease = new AuditedLease(limit: (long)limit * Megabyte);

        var rows = 0;
        await foreach (var chunk in source.ReadAsync([query], lease, Ct))
        {
            using (chunk)
            {
                rows += chunk.Count;
            }
        }

        Assert.Equal(1, rows);
        Assert.Equal(0, lease.Blocks);
        Assert.Empty(lease.Mistakes);
    }

    /// <summary>The text does not fit: an error of its own kind, nothing stays rented, and the only connection works again.</summary>
    [Fact]
    public async Task A_value_that_does_not_fit_ends_the_request_and_nothing_else()
    {
        var layer = await CreateLongTextsAsync();
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { MaxConnections = 1 });
        var source = sources.Get("city");
        var query = Features.Page(layer, await source.InspectAsync(layer, Ct), ["note", "name"]);

        for (var round = 0; round < 3; round++)
        {
            using var lease = new AuditedLease(limit: 2 * Megabyte + (round * Megabyte / 2));
            var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            {
                await foreach (var chunk in source.ReadAsync([query], lease, Ct))
                {
                    chunk.Dispose();
                }
            });

            Assert.Equal(ErrorKind.LimitReached, error.Kind);
            Assert.Equal(0, lease.Blocks);
            Assert.Empty(lease.Mistakes);
        }

        Assert.Equal(Rows, (await Features.ReadAsync(source, query)).Rows.Count);
    }

    /// <summary>
    /// The share is used up at the first block, at the second, and so on, until the whole answer fits. Wherever it
    /// happens, the blocks that the request has already come back. The table has long texts and a shape above 1 MB.
    /// </summary>
    [Fact]
    public async Task A_share_that_is_used_up_at_any_block_leaves_none_behind()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.blocks;
            CREATE TABLE reader_tests.blocks (id int PRIMARY KEY, note text, name text, geom geometry(Geometry, 3857));
            INSERT INTO reader_tests.blocks
              SELECT i, repeat('x', CASE WHEN i = 6 THEN 2000000 ELSE 300000 END), repeat('y', i * 10000), ST_SetSRID(CASE
                WHEN i = 9 THEN (SELECT ST_MakeLine(array_agg(ST_MakePoint(x, i) ORDER BY x)) FROM generate_series(1, 100000) x)
                ELSE ST_MakePoint(i, i) END, 3857)
              FROM generate_series(1, 12) i;
            """
        );
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { MaxConnections = 1 });
        var source = sources.Get("city");
        var layer = Layers.Layer("reader_tests.blocks");
        var query = Features.Page(layer, await source.InspectAsync(layer, Ct), ["note", "name"]);

        var rows = 0;
        var refused = 0;
        for (; rows < 12; refused++)
        {
            Assert.True(refused < 200, "the answer never fits");
            rows = 0;
            var (asked, refuseAt) = (0, refused);
            using var lease = new AuditedLease
            {
                OnGrow = () =>
                {
                    if (asked++ == refuseAt)
                    {
                        throw new MapvoltException(ErrorKind.LimitReached, "The share is used up.");
                    }
                },
            };
            try
            {
                await foreach (var chunk in source.ReadAsync([query], lease, Ct))
                {
                    rows += chunk.Count;
                    chunk.Dispose();
                }
            }
            catch (MapvoltException error) when (error.Kind == ErrorKind.LimitReached)
            {
                rows = 0;
            }

            Assert.True(lease.Blocks == 0, $"{lease.Blocks} blocks stayed when block {refused} was refused");
            Assert.Empty(lease.Mistakes);
        }

        Assert.InRange(refused, 10, 200); // else the blocks were not refused one by one
    }

    /// <summary>The bytes of the whole answer on a new connection, to know where its end is.</summary>
    private static async Task<long> BytesOfAnswerAsync(LayerQuery query)
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        await using var sources = ReaderDatabase.Sources(connection: proxy.ConnectionString);
        Assert.Equal(Rows, (await Features.ReadAsync(sources.Get("city"), query)).Rows.Count);
        return proxy.ServerBytes;
    }

    /// <summary>
    /// The database goes silent in the middle of a text of 3 MB, or when all rows are here and only the last message is
    /// missing. Then the call is given up with its blocks: they come back when it ends, once. The chunks that the reader
    /// got before stay as they were.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Silence_leaves_the_blocks_to_the_call_that_still_uses_them(bool atTheEnd)
    {
        var layer = await CreateLongTextsAsync();
        await using var direct = ReaderDatabase.Sources();
        var query = Features.Page(layer, await direct.Get("city").InspectAsync(layer, Ct), ["note", "name"]);
        var whole = await BytesOfAnswerAsync(query);
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        await using var sources = ReaderDatabase.Sources(connection: proxy.ConnectionString);
        proxy.FreezeAfterServerBytes(atTheEnd ? whole - 6 : 6_300_000); // in the text of row 74
        var lease = new AuditedLease();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var kept = new List<RawChunk>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var chunk in sources.Get("city").ReadAsync([query], lease, cancel.Token))
            {
                kept.Add(chunk);
            }
        });

        Assert.Equal(atTheEnd, lease.BlocksMayStayCalled);
        var rows = Check(kept, Assert.Fail);
        Assert.InRange(rows, 37, atTheEnd ? Rows - 1 : 73);
        kept.ForEach(chunk => chunk.Dispose());
        lease.Dispose();
        Assert.Equal(atTheEnd, lease.Blocks > 0);

        proxy.Thaw();
        await WaitForBlocksAsync(lease);
        Assert.Equal(0, lease.Blocks);
        Assert.Empty(lease.Mistakes);
    }

    /// <summary>
    /// Silence, the end of the deadline, a client that leaves, a connection that breaks and a share that is used up, all
    /// at random places. Every block comes back once, nobody touches it later, and no row is wrong or missing.
    /// </summary>
    [Fact]
    public async Task Every_block_comes_back_once_whatever_happens()
    {
        var layer = await CreateLongTextsAsync();
        await using var direct = ReaderDatabase.Sources();
        var facts = await direct.Get("city").InspectAsync(layer, Ct);
        var query = Features.Page(layer, facts, ["note", "name"]);
        var whole = await BytesOfAnswerAsync(query);
        var ends = new ConcurrentDictionary<string, int>();
        var mistakes = new ConcurrentQueue<string>();

        await Parallel.ForEachAsync(
            Enumerable.Range(0, 80),
            new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = Ct },
            async (round, ct) =>
            {
                var random = new Random(round);
                var refuseAt = random.Next(4) == 0 ? random.Next(1, 25) : int.MaxValue;
                var asked = 0;
                var lease = new AuditedLease
                {
                    OnGrow = () =>
                    {
                        if (Interlocked.Increment(ref asked) == refuseAt)
                        {
                            throw new MapvoltException(ErrorKind.LimitReached, "The share is used up.");
                        }
                    },
                };
                using var proxy = new StallingProxy(TestDatabase.ConnectionString());
                await using var sources = ReaderDatabase.Sources(connection: proxy.ConnectionString);
                proxy.FreezeAfterServerBytes(
                    (round % 4) switch
                    {
                        0 => random.Next(1, 4_000), // before the first row
                        1 => whole - random.Next(1, 40), // behind the last one
                        _ => random.NextInt64(1, whole),
                    }
                );
                using var cancel = new CancellationTokenSource(random.Next(1, 1200));
                using var thaw = new Timer(_ => proxy.Thaw(), null, random.Next(0, 2500), Timeout.Infinite);
                using var cut = new Timer(
                    _ => proxy.Dispose(),
                    null,
                    round % 5 == 0 ? random.Next(1, 1500) : Timeout.Infinite,
                    Timeout.Infinite
                );
                var leaveAfter = random.Next(3) == 0 ? random.Next(1, 8) : int.MaxValue;
                var kept = new List<RawChunk>();
                var end = "whole";
                try
                {
                    await foreach (var chunk in sources.Get("city").ReadAsync([query], lease, cancel.Token))
                    {
                        kept.Add(chunk);
                        if (kept.Count == leaveAfter)
                        {
                            end = "left";
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    end = "cancelled";
                }
                catch (MapvoltException error)
                {
                    end = error.Kind.ToString();
                }

                await Task.Delay(random.Next(60), ct); // the call that was given up may go on now
                void Mistake(string what) => mistakes.Enqueue($"round {round}, {end}: {what}");
                var rows = Check(kept, Mistake);
                if (end == "whole" && rows != Rows)
                {
                    Mistake($"{rows} rows");
                }

                kept.ForEach(chunk => chunk.Dispose());
                lease.Dispose();
                ends.AddOrUpdate(end + (lease.BlocksMayStayCalled ? ", given up" : ""), 1, (_, count) => count + 1);
                proxy.Thaw();
                await WaitForBlocksAsync(lease);
                if (lease.Blocks > 0)
                {
                    Mistake($"{lease.Blocks} blocks never came back");
                }

                foreach (var mistake in lease.Mistakes)
                {
                    Mistake(mistake);
                }
            }
        );

        output.WriteLine(string.Join("; ", ends.OrderBy(end => end.Key).Select(end => $"{end.Key}: {end.Value}")));
        Assert.Empty(mistakes);
        Assert.Contains("cancelled, given up", ends.Keys); // else nothing of all this was tried
    }
}
