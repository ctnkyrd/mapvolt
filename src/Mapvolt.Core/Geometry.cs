namespace Mapvolt.Core;

// ---- geometry ----
public enum GeometryKind : byte
{
    Empty,
    Point,
    Line,
    Polygon,
}

public enum GeometryEncoding : byte
{
    Twkb,
    Wkb,
}

/// <summary>Rows as they came from the database.</summary>
public abstract class RawChunk : IDisposable
{
    public required int Layer { get; init; } // index in the request
    public required int Sequence { get; init; } // 0, 1, 2 ... per layer, without gaps
    public required int Count { get; init; } // at most 1,024; fewer if data and attributes reach 1 MB
    public required bool IsLast { get; init; }
    public required GeometryEncoding Encoding { get; init; }
    public abstract ReadOnlySpan<int> Offsets { get; } // Count + 1 positions in Data
    public abstract ReadOnlySpan<byte> Data { get; }
    public abstract ReadOnlySpan<int> Rules { get; } // rule index; for the builder: class bits

    /// <summary>For sorting. Integer keys keep their order, all others are a 128 bit hash of their bytes.</summary>
    public abstract ReadOnlySpan<UInt128> Keys { get; }

    /// <summary>
    /// A value as UTF-8 text. <paramref name="column"/> is an index into <see cref="LayerQuery.Columns"/>. False: NULL.
    /// The text is valid until the chunk is disposed. A part of the key has the text of the database, from which it can
    /// read the value again; a column to write has the form of section 10 of the specification.
    /// </summary>
    public abstract bool TryValue(int row, int column, out ReadOnlySpan<byte> text);
    public abstract void Dispose();
}

/// <summary>Decoded rows. Doubles in table units, east first, without a local origin.</summary>
public abstract class GeometryBatch : IDisposable
{
    public abstract int FeatureCount { get; } // a mixed collection gives one per kind
    public abstract ReadOnlySpan<int> SourceRow { get; } // row in the chunk
    public abstract ReadOnlySpan<GeometryKind> Kinds { get; }
    public abstract ReadOnlySpan<int> Rules { get; }
    public abstract ReadOnlySpan<int> FirstPart { get; } // FeatureCount + 1
    public abstract ReadOnlySpan<int> FirstRing { get; } // parts + 1; ring 0 of a polygon part is the shell
    public abstract ReadOnlySpan<int> FirstVertex { get; } // rings + 1
    public abstract ReadOnlySpan<double> Xy { get; } // x0, y0, x1, y1 ...
    public abstract void Dispose();
}

public readonly record struct ShapeMeasure(float MinX, float MinY, float MaxX, float MaxY, float Area, float Length);

/// <summary>
/// The same shapes in the picture. Floats, origin at the top left corner. Complete in itself:
/// it outlives the GeometryBatch and waits until its layer is drawn.
/// </summary>
public abstract class PixelBatch : IDisposable
{
    public abstract ReadOnlySpan<GeometryKind> Kinds { get; }
    public abstract ReadOnlySpan<int> FirstPart { get; }
    public abstract ReadOnlySpan<int> FirstRing { get; }
    public abstract ReadOnlySpan<int> FirstVertex { get; }
    public abstract ReadOnlySpan<float> Xy { get; }
    public abstract ReadOnlySpan<ShapeMeasure> Measures { get; } // before thinning; empty for points
    public abstract void Dispose();
}

/// <summary>One entry per feature, 32 bytes (48 with Rule before Key). Drawing order: Rule descending, then Key.</summary>
public readonly record struct DrawItem(UInt128 Key, int Rule, int Batch, int Feature);

public sealed record AttributeColumn(string Name, AttributeType Type);

public enum AttributeType
{
    Boolean,
    Int32,
    Int64,
    Decimal,
    Double,
    Text,
    Date,
    Time,
    LocalDateTime,
    Instant,
    Duration,
    Bytes,
    Json,
}
