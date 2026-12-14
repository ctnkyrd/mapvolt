using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Projection;

/// <summary>A pixel batch in one block of the lease. The positions of its arrays follow from the capacities.</summary>
internal sealed class PixelStore : PixelBatch
{
    private readonly INativeBlock _block;
    private readonly Capacity _capacity;
    private Capacity _used;
    private bool _disposed;

    public PixelStore(IMemoryLease memory, Capacity capacity)
    {
        _capacity = capacity;
        _used = capacity;
        _block = memory.Rent(checked((int)capacity.Bytes));
    }

    /// <summary>How many entries each array has. <c>Measures</c> is 0 or the number of features.</summary>
    public readonly record struct Capacity(int Features, int Parts, int Rings, int Vertices, int Measures)
    {
        private static int MeasureSize => Unsafe.SizeOf<ShapeMeasure>();

        // Four byte values first, the single bytes last, so every array is aligned.
        public long XyAt => (long)Measures * MeasureSize;
        public long FirstPartAt => XyAt + ((long)Vertices * 2 * sizeof(float));
        public long FirstRingAt => FirstPartAt + (((long)Features + 1) * sizeof(int));
        public long FirstVertexAt => FirstRingAt + (((long)Parts + 1) * sizeof(int));
        public long KindsAt => FirstVertexAt + (((long)Rings + 1) * sizeof(int));
        public long Bytes => KindsAt + Features;
    }

    public override ReadOnlySpan<GeometryKind> Kinds => WriteKinds[.._used.Features];
    public override ReadOnlySpan<int> FirstPart => WriteFirstPart[..(_used.Features + 1)];
    public override ReadOnlySpan<int> FirstRing => WriteFirstRing[..(_used.Parts + 1)];
    public override ReadOnlySpan<int> FirstVertex => WriteFirstVertex[..(_used.Rings + 1)];
    public override ReadOnlySpan<float> Xy => WriteXy[..(_used.Vertices * 2)];
    public override ReadOnlySpan<ShapeMeasure> Measures => WriteMeasures[.._used.Measures];

    public Span<ShapeMeasure> WriteMeasures => At<ShapeMeasure>(0, _capacity.Measures);
    public Span<float> WriteXy => At<float>(_capacity.XyAt, _capacity.Vertices * 2);
    public Span<int> WriteFirstPart => At<int>(_capacity.FirstPartAt, _capacity.Features + 1);
    public Span<int> WriteFirstRing => At<int>(_capacity.FirstRingAt, _capacity.Parts + 1);
    public Span<int> WriteFirstVertex => At<int>(_capacity.FirstVertexAt, _capacity.Rings + 1);
    public Span<GeometryKind> WriteKinds => At<GeometryKind>(_capacity.KindsAt, _capacity.Features);

    /// <summary>
    /// Sets the final counts. A batch waits until its layer is drawn, so a block that is mostly empty after
    /// thinning is replaced by one that fits. This object is then disposed.
    /// </summary>
    public PixelStore Finish(Capacity used, IMemoryLease memory)
    {
        _used = used;
        if (used.Bytes > _capacity.Bytes / 8 * 7)
        {
            return this;
        }

        var tight = new PixelStore(memory, used);
        Measures.CopyTo(tight.WriteMeasures);
        Xy.CopyTo(tight.WriteXy);
        FirstPart.CopyTo(tight.WriteFirstPart);
        FirstRing.CopyTo(tight.WriteFirstRing);
        FirstVertex.CopyTo(tight.WriteFirstVertex);
        Kinds.CopyTo(tight.WriteKinds);
        Dispose();
        return tight;
    }

    public override void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _block.Dispose();
        }
    }

    private Span<T> At<T>(long offset, int count)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return MemoryMarshal.Cast<byte, T>(_block.Span.Slice((int)offset, count * Unsafe.SizeOf<T>()));
    }
}
