using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Every table of every source, without a database. It gives the rows of a page as asked and the number of all rows
/// for a count. It reads no filter and no box: those it only keeps, in <see cref="Queries"/>.
/// </summary>
internal sealed class FakeFeatures : IVectorSources, IVectorSource
{
    private readonly ConditionalWeakTable<RawChunk, Row[]> _rows = [];
    private int _open;

    /// <summary>Values by column. The point of row i is at (i, -i).</summary>
    public IReadOnlyList<Dictionary<string, string?>> Rows { get; set; } = Numbered(3);

    public ConcurrentQueue<LayerQuery> Queries { get; } = new();

    public int OpenQueries => Volatile.Read(ref _open);

    /// <summary>Runs after the query is known and before its rows come.</summary>
    public Func<CancellationToken, Task>? BeforeRows { get; set; }

    /// <summary>Thrown instead of rows.</summary>
    public Exception? Error { get; set; }

    /// <summary>The decoder cannot read this row of a page.</summary>
    public int Unreadable { get; set; } = -1;

    public static Dictionary<string, string?>[] Numbered(int count, int length = 0) =>
        [
            .. Enumerable
                .Range(1, count)
                .Select(i => new Dictionary<string, string?>
                {
                    ["id"] = i.ToString(CultureInfo.InvariantCulture),
                    ["kind"] = new string('k', length),
                }),
        ];

    public IVectorSource Get(string name) => this;

    public async IAsyncEnumerable<RawChunk> ReadAsync(
        IReadOnlyList<LayerQuery> queries,
        IMemoryLease memory,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        Interlocked.Increment(ref _open);
        try
        {
            var query = Assert.Single(queries);
            Queries.Enqueue(query);
            if (BeforeRows is { } wait)
            {
                await wait(ct);
            }
            if (Error is { } error)
            {
                throw error;
            }
            Row[] rows =
                query.Purpose == QueryPurpose.Count
                    ? [Row.Of([Rows.Count.ToString(CultureInfo.InvariantCulture)])]
                    :
                    [
                        .. Rows.Skip((int)Math.Min(query.Page!.StartIndex, int.MaxValue))
                            .Take(query.Page.Count)
                            .Select(
                                (values, i) =>
                                    Row.Of(
                                        [.. query.Columns.Select(column => values.GetValueOrDefault(column))],
                                        Shape.Point(FormattableString.Invariant($"{i + 1} {-(i + 1)}"))
                                    )
                            ),
                    ];
            var chunk = FakeChunk.Of(rows);
            _rows.Add(chunk, rows);
            yield return chunk;
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    public DecodeResult Decode(RawChunk chunk, IMemoryLease memory)
    {
        var rows = _rows.TryGetValue(chunk, out var known) ? known : throw new InvalidOperationException("Not ours.");
        return new DecodeResult(new Stored(new FakeBatch(rows)), Unreadable < 0 ? 0 : 1) { FirstSkipped = Unreadable };
    }

    public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
        throw new NotSupportedException();

    /// <summary>The shapes with their numbers, as a decoder gives them.</summary>
    private sealed class Stored(FakeBatch batch) : GeometryBatch
    {
        public override int FeatureCount => batch.FeatureCount;
        public override ReadOnlySpan<int> SourceRow => batch.SourceRow;
        public override ReadOnlySpan<GeometryKind> Kinds => batch.Kinds;
        public override ReadOnlySpan<int> Rules => batch.Rules;
        public override ReadOnlySpan<int> FirstPart => batch.FirstPart;
        public override ReadOnlySpan<int> FirstRing => batch.FirstRing;
        public override ReadOnlySpan<int> FirstVertex => batch.FirstVertex;
        public override ReadOnlySpan<double> Xy => batch.Answer;

        public override void Dispose() => batch.Dispose();
    }
}

/// <summary>The systems of the samples. Bounds become a thousand times larger, so that a moved box can be seen.</summary>
internal sealed class TestProjection : IProjection
{
    /// <summary>Every vertex fails.</summary>
    public bool HasNoPlace { get; set; }

    /// <summary>How much larger bounds become.</summary>
    public double Factor { get; init; } = 1000;

    public Crs Resolve(string id) =>
        id switch
        {
            "EPSG:4326" => Samples.Wgs84,
            "EPSG:3857" => Samples.Mercator,
            "EPSG:5254" => Samples.Tm30,
            "CRS:84" => GeometryPages.Crs84,
            _ => throw new InvalidOperationException($"Asked for {id}."),
        };

    public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others) => throw new NotSupportedException();

    public PixelBatch ToPixels(ICpuSlot s, GeometryBatch b, Crs f, MapView v, float t, IMemoryLease m) =>
        throw new NotSupportedException();

    public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy) => HasNoPlace && xy.Length > 0 ? 0 : -1;

    public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box) =>
        new Box(box.MinX * Factor, box.MinY * Factor, box.MaxX * Factor, box.MaxY * Factor);
}
