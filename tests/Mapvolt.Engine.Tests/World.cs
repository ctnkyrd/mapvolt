using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Render;

namespace Mapvolt.Engine.Tests;

/// <summary>One row of a fake table, in table units. One polygon ring, one line or one point.</summary>
internal sealed record Row(UInt128 Key, int Rule, GeometryKind Kind, params double[] Xy)
{
    /// <summary>Only for pages and counts: the values in the order of the query, so the key comes first.</summary>
    public string?[] Values
    {
        init => Texts = [.. value.Select(text => text is null ? null : Encoding.UTF8.GetBytes(text))];
    }

    public byte[]?[] Texts { get; private init; } = [];

    /// <summary>Only for pages: several shapes, whose vertices follow each other in <see cref="Xy"/>.</summary>
    public Shape[]? Shapes { get; init; }

    /// <summary>Only for pages: the decoder skips this row.</summary>
    public bool IsSurface { get; init; }
}

/// <param name="Parts">For each part the number of vertices of its rings.</param>
internal sealed record Shape(GeometryKind Kind, int[][] Parts);

/// <summary>
/// A source without a database. It takes its blocks from the lease as the real one does, and counts what is open.
/// </summary>
internal sealed class FakeSource : IVectorSource
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<Row>> _tables = new();
    private int _open;
    private int _calls;

    public int ChunkRows { get; set; } = 1024;

    /// <summary>Runs before each chunk with the number of chunks so far.</summary>
    public Func<int, CancellationToken, ValueTask>? BeforeChunk { get; set; }

    public Action? BeforeDecode { get; set; }

    /// <summary>False: takes its blocks without asking for room first.</summary>
    public bool AsksForRoom { get; set; } = true;

    /// <summary>Rows that the decoder reports as skipped, in each chunk of this table.</summary>
    public Dictionary<string, int> Skips { get; } = [];

    /// <summary>Ends without the last chunk of each layer.</summary>
    public bool LosesLastChunk { get; set; }

    /// <summary>Pages only: gives all rows, whatever the query asks for.</summary>
    public bool IgnoresPage { get; set; }

    /// <summary>The last chunk has no rows.</summary>
    public bool EndsEmpty { get; set; }

    /// <summary>Changes the layer and the number of a chunk.</summary>
    public Func<(int Layer, int Sequence), (int Layer, int Sequence)> Forge { get; set; } = chunk => chunk;

    public int OpenQueries => _open;

    public int Calls => _calls;

    public ConcurrentQueue<LayerQuery> Queries { get; } = new();

    public IReadOnlyList<Row> this[string table]
    {
        set => _tables[table] = value;
    }

    public async IAsyncEnumerable<RawChunk> ReadAsync(
        IReadOnlyList<LayerQuery> queries,
        IMemoryLease memory,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        Interlocked.Increment(ref _open);
        Interlocked.Increment(ref _calls);
        try
        {
            var chunks = 0;
            for (var layer = 0; layer < queries.Count; layer++)
            {
                Queries.Enqueue(queries[layer]);
                var rows = _tables[queries[layer].Layer.Definition.Table];
                if (queries[layer].Page is { } page && !IgnoresPage)
                {
                    rows = [.. rows.Skip((int)page.StartIndex).Take(page.Count)];
                }
                var sequence = 0;
                var end = rows.Count + (EndsEmpty ? 1 : 0);
                for (var first = 0; first == 0 || first < end; first += ChunkRows)
                {
                    ct.ThrowIfCancellationRequested();
                    if (BeforeChunk is { } wait)
                    {
                        await wait(chunks, ct);
                    }
                    var part = rows.Skip(first).Take(ChunkRows).ToArray();
                    var isLast = first + ChunkRows >= end;
                    if (isLast && LosesLastChunk)
                    {
                        break;
                    }
                    var bytes = part.Sum(Chunk.SizeOf);
                    if (AsksForRoom && !memory.TryGrow(bytes))
                    {
                        await memory.GrowAsync(bytes, ct);
                    }
                    chunks++;
                    var place = Forge((layer, sequence++));
                    yield return new Chunk(part, memory.Rent(bytes))
                    {
                        Table = queries[layer].Layer.Definition.Table,
                        IsPage = queries[layer].Purpose == QueryPurpose.Features,
                        Layer = place.Layer,
                        Sequence = place.Sequence,
                        Count = part.Length,
                        IsLast = isLast,
                        Encoding = GeometryEncoding.Wkb,
                    };
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    public DecodeResult Decode(RawChunk chunk, IMemoryLease memory)
    {
        BeforeDecode?.Invoke();
        var own = (Chunk)chunk;
        if (own.IsPage)
        {
            var surface = Array.FindIndex(own.Rows, row => row.IsSurface);
            var skipped = own.Rows.Count(row => row.IsSurface);
            return new DecodeResult(new PageShapes(own, memory), skipped) { FirstSkipped = surface };
        }
        return new DecodeResult(new Geometry(own, memory), Skips.GetValueOrDefault(own.Table));
    }

    public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct) =>
        throw new NotSupportedException();

    public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
        throw new NotSupportedException();

    private sealed class Chunk : RawChunk
    {
        private readonly INativeBlock _data;
        private readonly int[] _offsets;
        private readonly int[] _rules;
        private readonly UInt128[] _keys;

        public Chunk(Row[] rows, INativeBlock data)
        {
            _data = data;
            Rows = rows;
            _rules = [.. rows.Select(row => row.Rule)];
            _keys = [.. rows.Select(row => row.Key)];
            Kinds = [.. rows.Select(row => row.Kind)];
            _offsets = new int[rows.Length + 1];
            for (var i = 0; i < rows.Length; i++)
            {
                MemoryMarshal.AsBytes(rows[i].Xy.AsSpan()).CopyTo(data.Span[_offsets[i]..]);
                _offsets[i + 1] = _offsets[i] + SizeOf(rows[i]);
            }
        }

        public static int SizeOf(Row row) => row.Xy.Length * 8;

        public Row[] Rows { get; }
        public required string Table { get; init; }
        public required bool IsPage { get; init; }
        public GeometryKind[] Kinds { get; }
        public override ReadOnlySpan<int> Offsets => _offsets;
        public override ReadOnlySpan<byte> Data => _data.Span;
        public override ReadOnlySpan<int> Rules => _rules;
        public override ReadOnlySpan<UInt128> Keys => _keys;

        public override bool TryValue(int row, int column, out ReadOnlySpan<byte> text)
        {
            _ = _data.Span; // the texts live as long as the chunk
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, Rows[row].Texts.Length);
            text = Rows[row].Texts[column];
            return Rows[row].Texts[column] is not null;
        }

        public override void Dispose() => _data.Dispose();
    }

    private sealed class Geometry : GeometryBatch
    {
        private readonly GeometryKind[] _kinds;
        private readonly int[] _rules;
        private readonly int[] _one; // one part, one ring
        private readonly int[] _vertices;
        private readonly int[] _rows;
        private readonly INativeBlock _xy;

        public Geometry(Chunk chunk, IMemoryLease memory)
        {
            _kinds = chunk.Kinds;
            _rules = chunk.Rules.ToArray();
            // Rows with the same key are the shapes of one row, as a collection gives them.
            _rows = new int[chunk.Count];
            for (var i = 1; i < chunk.Count; i++)
            {
                _rows[i] = chunk.Keys[i] == chunk.Keys[i - 1] ? _rows[i - 1] : i;
            }
            _one = [.. Enumerable.Range(0, chunk.Count + 1)];
            _vertices = chunk.Offsets.ToArray().Select(offset => offset / 16).ToArray();
            _xy = memory.Rent(chunk.Data.Length);
            chunk.Data.CopyTo(_xy.Span);
        }

        public override int FeatureCount => _kinds.Length;
        public override ReadOnlySpan<int> SourceRow => _rows;
        public override ReadOnlySpan<GeometryKind> Kinds => _kinds;
        public override ReadOnlySpan<int> Rules => _rules;
        public override ReadOnlySpan<int> FirstPart => _one;
        public override ReadOnlySpan<int> FirstRing => _one;
        public override ReadOnlySpan<int> FirstVertex => _vertices;
        public override ReadOnlySpan<double> Xy => MemoryMarshal.Cast<byte, double>(_xy.Span);

        public override void Dispose() => _xy.Dispose();
    }

    /// <summary>Rows with several shapes, and without those that were skipped.</summary>
    private sealed class PageShapes : GeometryBatch
    {
        private readonly List<int> _rows = [];
        private readonly List<GeometryKind> _kinds = [];
        private readonly List<int> _parts = [0];
        private readonly List<int> _rings = [0];
        private readonly List<int> _vertices = [0];
        private readonly INativeBlock _xy;

        public PageShapes(Chunk chunk, IMemoryLease memory)
        {
            _xy = memory.Rent(chunk.Data.Length);
            for (var row = 0; row < chunk.Count; row++)
            {
                if (chunk.Rows[row].IsSurface)
                {
                    continue;
                }
                chunk.Rows[row].Xy.CopyTo(MemoryMarshal.Cast<byte, double>(_xy.Span)[(2 * _vertices[^1])..]);
                Shape[] one =
                [
                    new(
                        chunk.Kinds[row],
                        [
                            [chunk.Rows[row].Xy.Length / 2],
                        ]
                    ),
                ];
                foreach (var shape in chunk.Rows[row].Shapes ?? one)
                {
                    _rows.Add(row);
                    _kinds.Add(shape.Kind);
                    foreach (var part in shape.Parts)
                    {
                        foreach (var ring in part)
                        {
                            _vertices.Add(_vertices[^1] + ring);
                        }
                        _rings.Add(_vertices.Count - 1);
                    }
                    _parts.Add(_rings.Count - 1);
                }
            }
        }

        public override int FeatureCount => _kinds.Count;
        public override ReadOnlySpan<int> SourceRow => CollectionsMarshal.AsSpan(_rows);
        public override ReadOnlySpan<GeometryKind> Kinds => CollectionsMarshal.AsSpan(_kinds);
        public override ReadOnlySpan<int> Rules => new int[_kinds.Count];
        public override ReadOnlySpan<int> FirstPart => CollectionsMarshal.AsSpan(_parts);
        public override ReadOnlySpan<int> FirstRing => CollectionsMarshal.AsSpan(_rings);
        public override ReadOnlySpan<int> FirstVertex => CollectionsMarshal.AsSpan(_vertices);
        public override ReadOnlySpan<double> Xy => MemoryMarshal.Cast<byte, double>(_xy.Span);

        public override void Dispose() => _xy.Dispose();
    }
}

/// <summary>Metres to pixels, rounded to 1/256 pixel. "FAKE:deg" is a CRS with 100,000 m per unit.</summary>
internal sealed class FakeProjection : IProjection
{
    private const double World = 20_000_000;

    public static readonly Crs Metres = new("EPSG:3857", false, false, 1, new Box(-World, -World, World, World));
    public static readonly Crs Degrees = new("FAKE:deg", false, true, 111_319, new Box(-200, -200, 200, 200));

    /// <summary>Runs before each call for a page.</summary>
    public Action<ICpuSlot>? OnTransform { get; set; }

    /// <summary>Runs before each call for a map, with the system of the table.</summary>
    public Action<Crs>? OnPixels { get; set; }

    /// <summary>
    /// As a projection that has to transform: <see cref="ToPixels"/> holds room for the longest ring, two doubles per
    /// vertex, while it makes the pixels.
    /// </summary>
    public bool TransformsRings { get; set; }

    /// <summary>The vertices that fail, in the numbers they come in.</summary>
    public Func<double, double, bool>? HasNoPlace { get; set; }

    public Crs Resolve(string id) => id == Metres.Id ? Metres : Degrees;

    public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others) => throw new NotSupportedException();

    public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy)
    {
        Assert.NotNull(slot);
        OnTransform?.Invoke(slot);
        var failed = -1;
        for (var i = 0; HasNoPlace is { } isLost && i < xy.Length; i += 2)
        {
            if (isLost(xy[i], xy[i + 1]))
            {
                xy[i] = xy[i + 1] = double.PositiveInfinity; // as the real one, which goes on as well
                failed = failed < 0 ? i / 2 : failed;
            }
        }
        foreach (ref var value in xy)
        {
            value = from.Id == Metres.Id ? value / 100_000 : value * 100_000;
        }
        return failed;
    }

    public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box)
    {
        if (box.MinX < from.AreaOfUse.MinX || box.MaxX > from.AreaOfUse.MaxX)
        {
            return null;
        }
        double[] xy = [box.MinX, box.MinY, box.MaxX, box.MaxY];
        Transform(slot, from, to, xy);
        return new Box(xy[0], xy[1], xy[2], xy[3]);
    }

    public PixelBatch ToPixels(
        ICpuSlot slot,
        GeometryBatch batch,
        Crs from,
        MapView view,
        float thinning,
        IMemoryLease memory
    )
    {
        OnPixels?.Invoke(from);
        using var ring = TransformsRings ? memory.Rent(16 * LongestRing(batch)) : null;
        return new Pixels(batch, view, from.Id == Metres.Id ? 1 : 100_000, memory);
    }

    private static int LongestRing(GeometryBatch batch)
    {
        var starts = batch.FirstVertex;
        var longest = 0;
        for (var ring = 1; ring < starts.Length; ring++)
        {
            longest = Math.Max(longest, starts[ring] - starts[ring - 1]);
        }
        return longest;
    }

    private sealed class Pixels : PixelBatch
    {
        private readonly GeometryKind[] _kinds;
        private readonly int[] _one;
        private readonly int[] _vertices;
        private readonly ShapeMeasure[] _measures;
        private readonly INativeBlock _xy;

        public Pixels(GeometryBatch batch, MapView view, double unit, IMemoryLease memory)
        {
            _kinds = batch.Kinds.ToArray();
            _one = batch.FirstPart.ToArray();
            _vertices = batch.FirstVertex.ToArray();
            _measures = new ShapeMeasure[_kinds.Length];
            _xy = memory.Rent(batch.Xy.Length * 4);
            var source = batch.Xy;
            var xy = MemoryMarshal.Cast<byte, float>(_xy.Span);
            var scaleX = view.Size.Width / (view.Box.MaxX - view.Box.MinX);
            var scaleY = view.Size.Height / (view.Box.MaxY - view.Box.MinY);
            for (var i = 0; i < source.Length; i += 2)
            {
                xy[i] = (float)(Math.Round((source[i] * unit - view.Box.MinX) * scaleX * 256) / 256);
                xy[i + 1] = (float)(Math.Round((view.Box.MaxY - source[i + 1] * unit) * scaleY * 256) / 256);
            }
            for (var feature = 0; feature < _kinds.Length; feature++)
            {
                var own = xy[(2 * _vertices[feature])..(2 * _vertices[feature + 1])];
                var (x0, y0, x1, y1) = (float.MaxValue, float.MaxValue, float.MinValue, float.MinValue);
                for (var i = 0; i < own.Length; i += 2)
                {
                    (x0, x1) = (Math.Min(x0, own[i]), Math.Max(x1, own[i]));
                    (y0, y1) = (Math.Min(y0, own[i + 1]), Math.Max(y1, own[i + 1]));
                }
                if (own.ContainsAny(float.NaN, float.PositiveInfinity, float.NegativeInfinity))
                {
                    _kinds[feature] = GeometryKind.Empty; // as the real one
                }
                _measures[feature] = new ShapeMeasure(x0, y0, x1, y1, (x1 - x0) * (y1 - y0), 0);
            }
        }

        public override ReadOnlySpan<GeometryKind> Kinds => _kinds;
        public override ReadOnlySpan<int> FirstPart => _one;
        public override ReadOnlySpan<int> FirstRing => _one;
        public override ReadOnlySpan<int> FirstVertex => _vertices;
        public override ReadOnlySpan<float> Xy => MemoryMarshal.Cast<byte, float>(_xy.Span);
        public override ReadOnlySpan<ShapeMeasure> Measures => _measures;

        public override void Dispose() => _xy.Dispose();
    }
}

/// <summary>The pixels as they are, so that tests need no decoder.</summary>
internal sealed class RawEncoder : IImageEncoder
{
    public string ContentType => "test/raw";

    public void Encode(Picture picture, bool opaque, IBufferWriter<byte> output) => output.Write(picture.Pixels);
}

/// <summary>The Engine with a fake source and projection, the real painter and the real memory.</summary>
internal sealed class World : IVectorSources, IDisposable
{
    public static readonly Rgba White = new(255, 255, 255, 255);

    private readonly Dictionary<string, FakeSource> _sources = [];

    public World(
        int slots = 4,
        long container = 1L << 30,
        MapRules? rules = null,
        IImageEncoder? encoder = null,
        IRasterizer? rasterizer = null
    )
    {
        Slots = new CpuSlots(slots);
        Budget = new MemoryBudget(container);
        Renderer = new MapRenderer(
            this,
            Projection,
            rasterizer ?? new SkiaRasterizer(),
            encoder ?? new RawEncoder(),
            Budget,
            Slots,
            rules ?? MapRules.Default
        );
    }

    public CpuSlots Slots { get; }
    public MemoryBudget Budget { get; }
    public MapRenderer Renderer { get; }
    public FakeProjection Projection { get; } = new();

    public LimitSettings Limits { get; set; } = new(TimeSpan.FromSeconds(20), 2_000_000, 128L << 20, 10_000, null);

    public FakeSource Source => Add("city");

    public FakeSource Add(string name) =>
        _sources.TryGetValue(name, out var source) ? source : _sources[name] = new FakeSource();

    public IVectorSource Get(string name) => _sources[name];

    public Snapshot Snapshot =>
        new(
            1,
            "digest",
            new ServerSettings("Test", null, [], [], ["EPSG:3857"], null, Limits),
            [],
            [],
            FrozenDictionary<string, CompiledLayer>.Empty
        );

    public static MapLayer Layer(string name, CompiledStyle style, string source = "city", Crs? crs = null) =>
        new(
            new CompiledLayer(
                new LayerDefinition(
                    name,
                    name,
                    "",
                    source,
                    name,
                    null,
                    null,
                    [],
                    null,
                    null,
                    LayerServices.Wms,
                    null,
                    null,
                    OverviewMode.Off,
                    null,
                    FrozenDictionary<string, LayerRights>.Empty // the Engine learns nothing about access
                ),
                new LayerFacts(crs ?? FakeProjection.Metres, null, [], true, 0, null, null, [], []),
                "digest",
                [],
                [style],
                new LayerExtent(new Box(-180, -90, 180, 90), [])
            ),
            style
        );

    public static CompiledStyle Style(params CompiledRule[] rules) => new("default", 1, [.. rules]);

    public static CompiledRule Rule(
        Rgba? fill = null,
        Stroke? line = null,
        Symbol? symbol = null,
        double from = 0,
        double to = double.PositiveInfinity
    ) => new(-1, from, to, fill, line, symbol);

    /// <summary>One metre is one pixel, the origin is the lower left corner.</summary>
    public static MapRequest Request(int width, int height, params MapLayer[] layers) =>
        Request(new Box(0, 0, width, height), new PixelSize(width, height), layers);

    public static MapRequest Request(Box box, PixelSize size, params MapLayer[] layers) =>
        new([.. layers], new MapView(FakeProjection.Metres, box, size), 5_000, false, White);

    public ValueTask<MapResult> RenderAsync(MapRequest request) =>
        Renderer.RenderAsync(Snapshot, request, TestContext.Current.CancellationToken);

    public Task<byte[]> BytesAsync(MapRequest request) =>
        CancellableAsync(request, TestContext.Current.CancellationToken);

    public async Task<byte[]> CancellableAsync(MapRequest request, CancellationToken ct)
    {
        using var result = await Renderer.RenderAsync(Snapshot, request, ct);
        return await BytesOf(result);
    }

    public static async Task<byte[]> BytesOf(MapResult result)
    {
        var stream = new MemoryStream();
        var writer = System.IO.Pipelines.PipeWriter.Create(stream, new(leaveOpen: true));
        await result.CopyToAsync(writer, CancellationToken.None);
        await writer.CompleteAsync();
        Assert.Equal(result.Length, stream.Length);
        return stream.ToArray();
    }

    /// <summary>Nothing is left of any request: no memory, no slot, no permit, no query.</summary>
    public void AssertIdle()
    {
        Assert.Equal(0, Budget.BytesInUse);
        Assert.Equal(0, Budget.BytesHeld(MemoryShare.Maps));
        Assert.Equal(0, Budget.BytesHeld(MemoryShare.Features));
        Assert.All(Enum.GetValues<BookingKind>(), kind => Assert.Equal(0, Budget.Load.Booked(kind)));
        Assert.Equal(0, Budget.LostBlocks);
        Assert.Equal(0, Slots.InUse);
        Assert.Equal(0, Slots.HeavyInUse);
        Assert.Equal(0, Slots.Waiting);
        Assert.All(_sources.Values, source => Assert.Equal(0, source.OpenQueries));
    }

    public void Dispose() => Slots.Dispose();

    public static Row[] Parcels(int count, int seed = 1, double extent = 256, double size = 6, int rules = 1)
    {
        var random = new Random(seed);
        var rows = new Row[count];
        for (var i = 0; i < count; i++)
        {
            var (x, y) = (random.NextDouble() * extent, random.NextDouble() * extent);
            var (w, h) = (size * (0.5 + random.NextDouble()), size * (0.5 + random.NextDouble()));
            rows[i] = new Row(
                (UInt128)i,
                random.Next(rules),
                GeometryKind.Polygon,
                [x, y, x + w, y + 1, x + w, y + h, x, y + h, x, y]
            );
        }
        return rows;
    }
}
