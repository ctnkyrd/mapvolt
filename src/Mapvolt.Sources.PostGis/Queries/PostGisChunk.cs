using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>Rows in one block of the lease: keys, positions, rules, then the bytes of the geometries.</summary>
internal sealed class PostGisChunk(INativeBlock? block, int dataBytes) : RawChunk
{
    private static readonly int[] _noRows = [0];
    private bool _disposed;

    /// <summary>NULL stands for a surface that cannot be drawn. Rows with NULL in the table were not read.</summary>
    public bool NullIsSkipped { get; init; }

    public static long Size(int count, long dataBytes) => DataAt(count) + dataBytes;

    public override ReadOnlySpan<UInt128> Keys => WriteKeys;
    public override ReadOnlySpan<int> Offsets => block is null ? _noRows : WriteOffsets;
    public override ReadOnlySpan<int> Rules => WriteRules;
    public override ReadOnlySpan<byte> Data => WriteData;

    /// <summary>Maps read no columns.</summary>
    public override bool TryValue(int row, int column, out ReadOnlySpan<byte> text) =>
        throw new ArgumentOutOfRangeException(nameof(column));

    public Span<UInt128> WriteKeys => At<UInt128>(0, Count);
    public Span<int> WriteOffsets => At<int>(OffsetsAt(Count), Count + 1);
    public Span<int> WriteRules => At<int>(RulesAt(Count), Count);
    public Span<byte> WriteData => At<byte>(DataAt(Count), dataBytes);

    public override void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            block?.Dispose();
        }
    }

    private static int OffsetsAt(int count) => count * Unsafe.SizeOf<UInt128>();

    private static int RulesAt(int count) => OffsetsAt(count) + ((count + 1) * sizeof(int));

    public static int DataAt(int count) => RulesAt(count) + (count * sizeof(int));

    private Span<T> At<T>(int offset, int count)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return block is null ? [] : MemoryMarshal.Cast<byte, T>(block.Span.Slice(offset, count * Unsafe.SizeOf<T>()));
    }
}
