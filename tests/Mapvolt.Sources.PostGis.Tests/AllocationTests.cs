using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>No object per row: a map of a city has half a million of them.</summary>
public sealed class AllocationTests(ITestOutputHelper output)
{
    private const int Rows = 100_000;

    /// <summary>
    /// The smallest object on a 64-bit machine has 24 bytes, so one object per row is at least twice this limit,
    /// on every machine. What a request or a chunk of 1,024 rows needs stays far below it.
    /// </summary>
    private const double BytesPerRow = 12;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null, 1)]
    [InlineData(null, 21)]
    [InlineData("id", 21)]
    [InlineData("big", 21)]
    [InlineData("code", 21)]
    public async Task Reading_a_row_creates_no_object(string? key, int rules)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            CREATE TABLE IF NOT EXISTS reader_tests.rows AS
              SELECT i AS id, i::bigint * -1000000 AS big, 'code ' || i AS code,
                     ST_SetSRID(ST_MakeLine(ST_MakePoint(i, 0), ST_MakePoint(i + 10, 20)), 3857)::geometry(LineString, 3857) AS geom
              FROM generate_series(1, {Rows}) i;
            ANALYZE reader_tests.rows;
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        // Every row gets the last rule. The driver keeps ready tasks for small numbers, so 20 tells more than 0.
        var style = Layers.Style([.. Enumerable.Repeat(Layers.Rule(from: 1e9), rules - 1), Layers.Rule()]);
        var layer = Layers.Layer("reader_tests.rows", key: key is null ? null : [key]);
        var query = Layers.Query(layer, await source.InspectAsync(layer, Ct), Layers.Everything, style: style);

        await CheckAsync(source, query, BytesPerRow);
    }

    /// <summary>
    /// A page with six values per row. 10,000 rows may create 100 KB of objects in all (acceptance test 10 of the WFS),
    /// so one object per row, or one text per value, is far beyond the limit.
    /// </summary>
    [Fact]
    public async Task Reading_six_values_of_a_feature_creates_no_object()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            CREATE TABLE IF NOT EXISTS reader_tests.six AS
              SELECT i AS id, 'name ' || i AS name, i * 0.5::float8 AS width, i::numeric / 8 AS cost, i % 2 = 0 AS open,
                     '2026-12-14'::date + i % 1000 AS built, now() + i * interval '1 s' AS seen,
                     ST_SetSRID(ST_MakePoint(i, 0), 3857)::geometry(Point, 3857) AS geom
              FROM generate_series(1, {Rows}) i;
            ANALYZE reader_tests.six;
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Layers.Layer("reader_tests.six", key: ["id"]);
        var facts = await source.InspectAsync(layer, Ct);
        string[] columns = ["name", "width", "cost", "open", "built", "seen"];

        await CheckAsync(source, Features.Page(layer, facts, columns, Rows), limit: 10);
    }

    private async Task CheckAsync(IVectorSource source, LayerQuery query, double limit)
    {
        using var watch = new AllocationWatch();
        var rounds = new List<(DateTime From, DateTime To)>();
        for (var round = 0; round < 5; round++)
        {
            var from = DateTime.UtcNow;
            await ReadAsync(source, query);
            rounds.Add((from, DateTime.UtcNow));
            await Task.Delay(150, Ct); // the runtime replaces its first, quick translation of the code in a pause
        }

        // The reader may allocate so little that the runtime reports nothing at all. So the test allocates a known
        // amount itself, after the last round. Without a report of that, the watch is blind and the test proves nothing.
        var proofFrom = DateTime.UtcNow;
        var proof = new byte[10_000][];
        for (var i = 0; i < proof.Length; i++)
        {
            proof[i] = new byte[1_000];
        }

        await Task.Delay(500, Ct); // the events come late
        GC.KeepAlive(proof);
        var seen = watch.Between(proofFrom, DateTime.UtcNow).Sum(item => item.Bytes);
        Assert.True(seen > 5_000_000, $"the runtime reported {seen} of 10,000,000 bytes, so this test proves nothing");

        // The first rounds fill the pools and run the quick translation, which allocates more. The best one counts.
        var best = rounds.Select(round => watch.Between(round.From, round.To)).MinBy(PerRow)!;
        foreach (var (type, bytes) in best.OrderByDescending(item => item.Bytes).Take(6))
        {
            output.WriteLine($"{(double)bytes / Rows, 8:F2} bytes per row: {type}");
        }

        Assert.True(PerRow(best) < limit, $"{PerRow(best):F1} bytes per row, the limit is {limit}");
    }

    private static double PerRow(List<(string Type, long Bytes)> found) =>
        found.Where(item => !IsDebugOnly(item.Type)).Sum(item => item.Bytes) / (double)Rows;

    /// <summary>In a Debug build the compiler makes a class of every async method, in a Release build a struct.</summary>
    private static bool IsDebugOnly(string type) =>
        type.StartsWith('<') && type.Contains(">d__", StringComparison.Ordinal);

    private static async Task ReadAsync(IVectorSource source, LayerQuery query)
    {
        var rows = 0;
        await foreach (var chunk in source.ReadAsync([query], new PooledLease(), Ct))
        {
            rows += chunk.Count;
            for (var column = 0; column < (query.Columns.IsDefault ? 0 : query.Columns.Length); column++)
            {
                Assert.True(chunk.TryValue(chunk.Count - 1, column, out var text) && text.Length > 0);
            }

            chunk.Dispose();
        }

        Assert.Equal(Rows, rows);
    }

    /// <summary>The runtime names the type of one object in about every 100 KB that are allocated.</summary>
    private sealed class AllocationWatch : EventListener
    {
        private const string Tick = "GCAllocationTick";
        private readonly ConcurrentQueue<(DateTime Time, string Type, long Bytes)> _seen = new();

        public List<(string Type, long Bytes)> Between(DateTime from, DateTime to) =>
            [
                .. _seen
                    .Where(item => item.Time >= from && item.Time <= to)
                    .GroupBy(item => item.Type)
                    .Select(group => (group.Key, group.Sum(item => item.Bytes))),
            ];

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
            {
                EnableEvents(source, EventLevel.Verbose, (EventKeywords)1); // 1: the garbage collector
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs data)
        {
            if (
                data.EventName?.StartsWith(Tick, StringComparison.Ordinal) != true
                || data.PayloadNames is not { } names
            )
            {
                return;
            }

            var type = data.Payload![names.IndexOf("TypeName")] as string ?? "";
            var bytes = Convert.ToInt64(
                data.Payload[names.IndexOf("AllocationAmount64")],
                System.Globalization.CultureInfo.InvariantCulture
            );
            _seen.Enqueue((data.TimeStamp.ToUniversalTime(), type, bytes));
        }
    }

    /// <summary>Blocks from the shared pool, so that the memory of the geometries does not count.</summary>
    private sealed class PooledLease : IMemoryLease
    {
        public bool TryGrow(long bytes) => true;

        public ValueTask GrowAsync(long bytes, CancellationToken ct) => ValueTask.CompletedTask;

        public INativeBlock Rent(int bytes) => new Block(bytes);

        public void BlocksMayStay() => throw new NotSupportedException();

        public void Dispose() { }

        private sealed class Block(int bytes) : INativeBlock
        {
            private readonly byte[] _bytes = ArrayPool<byte>.Shared.Rent(bytes);

            public Span<byte> Span => _bytes.AsSpan(0, bytes);

            public void Dispose() => ArrayPool<byte>.Shared.Return(_bytes);
        }
    }
}
