using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Decoding;

/// <summary>Decoded rows in one block of the lease. The positions of the arrays follow from the counted capacities.</summary>
internal sealed class DecodedBatch : GeometryBatch
{
    private readonly INativeBlock _block;
    private readonly int _features;
    private readonly int _parts;
    private readonly int _rings;
    private readonly int _vertices;
    private bool _disposed;

    private DecodedBatch(INativeBlock block, int features, int parts, int rings, int vertices)
    {
        (_block, _features, _parts, _rings, _vertices) = (block, features, parts, rings, vertices);
    }

    /// <summary>Null if the arrays would not fit into one block of 2 GB.</summary>
    public static DecodedBatch? TryCreate(IMemoryLease memory, long features, long parts, long rings, long vertices)
    {
        var bytes =
            (vertices * 2 * sizeof(double))
            + (((4 * features) + parts + rings + 3) * sizeof(int)) // two arrays per row, three of positions
            + features;
        return bytes > int.MaxValue
            ? null
            : new DecodedBatch(memory.Rent((int)bytes), (int)features, (int)parts, (int)rings, (int)vertices);
    }

    public int UsedFeatures { get; private set; }
    public int UsedParts { get; private set; }
    public int UsedRings { get; private set; }
    public int UsedVertices { get; private set; }

    public override int FeatureCount => UsedFeatures;
    public override ReadOnlySpan<int> SourceRow => WriteSourceRow[..UsedFeatures];
    public override ReadOnlySpan<GeometryKind> Kinds => WriteKinds[..UsedFeatures];
    public override ReadOnlySpan<int> Rules => WriteRules[..UsedFeatures];
    public override ReadOnlySpan<int> FirstPart => WriteFirstPart[..(UsedFeatures + 1)];
    public override ReadOnlySpan<int> FirstRing => WriteFirstRing[..(UsedParts + 1)];
    public override ReadOnlySpan<int> FirstVertex => WriteFirstVertex[..(UsedRings + 1)];
    public override ReadOnlySpan<double> Xy => WriteXy[..(UsedVertices * 2)];

    // Doubles, then integers, then bytes: every array is aligned.
    private long IntegersAt => (long)_vertices * 2 * sizeof(double);

    public Span<double> WriteXy => At<double>(0, _vertices * 2);
    public Span<int> WriteSourceRow => Integers(0, _features);
    public Span<int> WriteRules => Integers(_features, _features);
    public Span<int> WriteFirstPart => Integers(2L * _features, _features + 1);
    public Span<int> WriteFirstRing => Integers((3L * _features) + 1, _parts + 1);
    public Span<int> WriteFirstVertex => Integers((3L * _features) + _parts + 2, _rings + 1);
    public Span<GeometryKind> WriteKinds =>
        At<GeometryKind>(IntegersAt + (((4L * _features) + _parts + _rings + 3) * sizeof(int)), _features);

    public void Finish(int features, int parts, int rings, int vertices) =>
        (UsedFeatures, UsedParts, UsedRings, UsedVertices) = (features, parts, rings, vertices);

    public override void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _block.Dispose();
        }
    }

    private Span<int> Integers(long index, int count) => At<int>(IntegersAt + (index * sizeof(int)), count);

    private Span<T> At<T>(long offset, int count)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return MemoryMarshal.Cast<byte, T>(_block.Span.Slice((int)offset, count * Unsafe.SizeOf<T>()));
    }
}
