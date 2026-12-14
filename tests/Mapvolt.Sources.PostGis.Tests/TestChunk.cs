using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>A chunk made of byte rows, for the decoders alone.</summary>
internal sealed class TestChunk(byte[][] rows) : RawChunk
{
    private readonly int[] _offsets = [0, .. rows.Select((_, i) => rows.Take(i + 1).Sum(row => row.Length))];
    private readonly byte[] _data = [.. rows.SelectMany(row => row)];

    public static TestChunk Of(GeometryEncoding encoding, params byte[][] rows) =>
        new(rows)
        {
            Layer = 0,
            Sequence = 0,
            Count = rows.Length,
            IsLast = true,
            Encoding = encoding,
        };

    public override ReadOnlySpan<int> Offsets => _offsets;
    public override ReadOnlySpan<byte> Data => _data;
    public override ReadOnlySpan<int> Rules => new int[rows.Length];
    public override ReadOnlySpan<UInt128> Keys => new UInt128[rows.Length];

    public override bool TryValue(int row, int column, out ReadOnlySpan<byte> text) =>
        throw new ArgumentOutOfRangeException(nameof(column));

    public override void Dispose() { }
}
