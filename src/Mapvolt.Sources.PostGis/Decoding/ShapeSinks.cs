using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Decoding;

/// <summary>Receives what a decoder finds. The first pass counts, the second writes.</summary>
internal interface IShapeSink
{
    /// <summary>False: the decoder steps over this geometry. Used for collections, one pass per kind.</summary>
    bool Wants(GeometryKind kind);

    void BeginPart(GeometryKind kind);

    /// <summary>Room for the numbers of a ring, or an empty span if they are not needed.</summary>
    Span<double> Ring(int points);

    /// <summary>The numbers are written into the span that <see cref="Ring"/> gave.</summary>
    void EndRing();

    void EndPart();
}

/// <summary>Counts without reading coordinates. The result is an upper limit: empty parts are dropped later.</summary>
internal struct CountingSink : IShapeSink
{
    public long Parts;
    public long Rings;
    public long Vertices;
    private int _kinds;

    public readonly bool Has(GeometryKind kind) => (_kinds & (1 << (int)kind)) != 0;

    /// <summary>A mixed collection gives one feature per kind, everything else one.</summary>
    public readonly int Features => Math.Max(1, System.Numerics.BitOperations.PopCount((uint)_kinds));

    public readonly bool Wants(GeometryKind kind) => true;

    public void BeginPart(GeometryKind kind)
    {
        _kinds |= 1 << (int)kind;
        Parts++;
    }

    public Span<double> Ring(int points)
    {
        Rings++;
        Vertices += points;
        return default;
    }

    public readonly void EndRing() { }

    public readonly void EndPart() { }
}

/// <summary>Writes the parts of one kind into a batch, turns rings and tests every coordinate.</summary>
internal ref struct WritingSink(DecodedBatch batch) : IShapeSink
{
    /// <summary>Above this a coordinate is damaged data, whatever the coordinate system (section 4 of the specification).</summary>
    private const double Largest = 1e9;

    private readonly Span<int> _firstRing = batch.WriteFirstRing;
    private readonly Span<int> _firstVertex = batch.WriteFirstVertex;
    private readonly Span<double> _xy = batch.WriteXy;
    private Span<double> _ring;
    private GeometryKind _partKind;
    private int _partRings;
    private bool _dropPart;

    public GeometryKind Only;
    public int Parts;
    public int Rings;
    public int Vertices;

    /// <summary>A coordinate is NaN, infinite or too large.</summary>
    public bool OutOfRange;

    public readonly bool Wants(GeometryKind kind) => kind == Only;

    public void BeginPart(GeometryKind kind)
    {
        _partKind = kind;
        _partRings = 0;
        _dropPart = false;
    }

    public Span<double> Ring(int points)
    {
        _ring = _xy.Slice(Vertices * 2, points * 2);
        return _ring;
    }

    public void EndRing()
    {
        // WKB writes an empty point as two NaN. A polygon without a shell has no holes either.
        var empty =
            _ring.IsEmpty || (_partKind == GeometryKind.Point && double.IsNaN(_ring[0]) && double.IsNaN(_ring[1]));
        if (empty || _dropPart)
        {
            _dropPart |= _partRings == 0;
            return;
        }

        if (_partKind == GeometryKind.Polygon)
        {
            Turn(shell: _partRings == 0);
        }
        else
        {
            foreach (var value in _ring)
            {
                OutOfRange |= !(Math.Abs(value) <= Largest);
            }
        }

        _partRings++;
        Vertices += _ring.Length / 2;
        _firstVertex[++Rings] = Vertices;
    }

    public void EndPart()
    {
        if (_partRings > 0)
        {
            _firstRing[++Parts] = Rings;
        }
    }

    /// <summary>Shells run against the clock (y up), holes with it, so a non-zero fill is right for any stored direction.</summary>
    private void Turn(bool shell)
    {
        double x0 = _ring[0],
            y0 = _ring[1],
            lastX = 0,
            lastY = 0,
            area = 0;
        for (var i = 0; i + 1 < _ring.Length; i += 2)
        {
            OutOfRange |= !(Math.Abs(_ring[i]) <= Largest && Math.Abs(_ring[i + 1]) <= Largest);
            double x = _ring[i] - x0,
                y = _ring[i + 1] - y0;
            area += (lastX * y) - (x * lastY);
            (lastX, lastY) = (x, y);
        }

        if (shell ? area < 0 : area > 0)
        {
            // Reversing all numbers swaps x and y as well, so whole vertices are moved.
            System.Runtime.InteropServices.MemoryMarshal.Cast<double, Vertex>(_ring).Reverse();
        }
    }

    private readonly record struct Vertex(double X, double Y);
}
