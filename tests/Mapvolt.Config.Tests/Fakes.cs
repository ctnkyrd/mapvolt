using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>A source that answers from a table of columns, or as a test says.</summary>
internal sealed class FakeSource : IVectorSource
{
    private readonly Dictionary<string, ImmutableArray<AttributeColumn>> _tables = new(StringComparer.Ordinal);
    private int _running;
    private int _most;

    public Func<LayerDefinition, CancellationToken, ValueTask<LayerFacts>>? Behaviour { get; set; }
    public TimeSpan Delay { get; set; }
    public GeometryKind? Kind { get; set; }
    public int Calls { get; private set; }
    public int MostAtOnce => _most;

    public static FakeSource ForExample()
    {
        var source = new FakeSource();
        foreach (var (table, columns) in Example.Tables)
        {
            source.AddTable(table, columns);
        }

        return source;
    }

    public FakeSource AddTable(string table, params (string Name, AttributeType Type)[] columns)
    {
        _tables[table] = [.. columns.Select(c => new AttributeColumn(c.Name, c.Type))];
        return this;
    }

    public async ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct)
    {
        Interlocked.Increment(ref _running);
        try
        {
            lock (this)
            {
                Calls++;
                _most = Math.Max(_most, _running);
            }

            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, ct);
            }

            if (Behaviour is not null)
            {
                return await Behaviour(layer, ct);
            }

            var columns = _tables.GetValueOrDefault(layer.Table, []);
            return Facts(columns, Kind);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    public static LayerFacts Facts(
        ImmutableArray<AttributeColumn> columns,
        GeometryKind? kind = null,
        bool? overlap = null
    ) => new(FakeProjection.Mercator, kind, [], false, 1000, null, overlap, columns, []);

    public IAsyncEnumerable<RawChunk> ReadAsync(
        IReadOnlyList<LayerQuery> queries,
        IMemoryLease memory,
        CancellationToken ct
    ) => throw new NotSupportedException();

    public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => throw new NotSupportedException();

    public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
        ValueTask.FromResult<DataFingerprint?>(null);
}

internal sealed class FakeSources(FakeSource source) : IVectorSources
{
    public IVectorSource Get(string name) => source;
}

/// <summary>
/// EPSG:3857, EPSG:4326 and CRS:84 with the spherical formula, as PostGIS gives them (the world of EPSG:3857 ends at
/// 85.0511287798066 degrees). Counts the states it keeps in slots, to see that the compiler gives them back.
/// </summary>
internal sealed class FakeProjection : IProjection
{
    private const double Radius = 6378137;
    private const double Edge = Radius * Math.PI;

    public static readonly Crs Mercator = new("EPSG:3857", false, false, 1, new Box(-Edge, -Edge, Edge, Edge));
    public static readonly Crs Wgs84 = new("EPSG:4326", true, true, Math.PI / 180, new Box(-180, -90, 180, 90));

    public static readonly Crs Crs84 = Wgs84 with { Id = "CRS:84", NorthFirst = false };

    public int StatesCreated { get; private set; }
    public int StatesAlive { get; private set; }

    public Crs Resolve(string id) =>
        id switch
        {
            "EPSG:3857" => Mercator,
            "EPSG:4326" => Wgs84,
            "CRS:84" => Crs84,
            _ => throw new MapvoltException(ErrorKind.UnknownCrs, $"The coordinate system {id} is not known."),
        };

    public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others) =>
        table with
        {
            Operations = Resolve(table.Id).Operations,
        }; // none; an unknown system throws

    public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box)
    {
        _ = slot.State(() => new State(this));
        return (from.IsGeographic, to.IsGeographic) switch
        {
            (true, false) => new Box(X(box.MinX), Y(box.MinY), X(box.MaxX), Y(box.MaxY)),
            (false, true) => new Box(Lon(box.MinX), Lat(box.MinY), Lon(box.MaxX), Lat(box.MaxY)),
            _ => box,
        };
    }

    public static double X(double lon) => Radius * lon * Math.PI / 180;

    public static double Y(double lat) => Radius * Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360));

    public static double Lon(double x) => x / Radius * 180 / Math.PI;

    public static double Lat(double y) => (2 * Math.Atan(Math.Exp(y / Radius)) - Math.PI / 2) * 180 / Math.PI;

    public PixelBatch ToPixels(
        ICpuSlot slot,
        GeometryBatch batch,
        Crs from,
        MapView view,
        float thinning,
        IMemoryLease memory
    ) => throw new NotSupportedException();

    public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy) => throw new NotSupportedException();

    private sealed class State : IDisposable
    {
        private readonly FakeProjection _owner;

        public State(FakeProjection owner)
        {
            _owner = owner;
            owner.StatesCreated++;
            owner.StatesAlive++;
        }

        public void Dispose() => _owner.StatesAlive--;
    }
}
