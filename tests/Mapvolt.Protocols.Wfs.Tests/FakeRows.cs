using System.Globalization;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Parts, their rings, and the numbers of each ring in the CRS of the answer, east first. A part of a point or a line
/// has one ring, as from the decoder.
/// </summary>
internal sealed record Shape(GeometryKind Kind, double[][][] Parts)
{
    /// <summary>One text per part: positions with a comma between them, rings with a slash.</summary>
    public static Shape Point(params string[] parts) => new(GeometryKind.Point, Read(parts));

    public static Shape Line(params string[] parts) => new(GeometryKind.Line, Read(parts));

    public static Shape Polygon(params string[] parts) => new(GeometryKind.Polygon, Read(parts));

    private static double[][][] Read(string[] parts) =>
        [.. parts.Select(part => part.Split('/').Select(Ring).ToArray())];

    private static double[] Ring(string text) =>
        [
            .. text.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
                .Select(number => double.Parse(number, CultureInfo.InvariantCulture)),
        ];
}

/// <summary>A row with its texts in the order of the query: first the key, then the columns to write. Null: NULL.</summary>
internal sealed record Row(byte[]?[] Texts, Shape[] Shapes)
{
    public static Row Of(string?[] texts, params Shape[] shapes) =>
        new([.. texts.Select(text => text is null ? null : Encoding.UTF8.GetBytes(text))], shapes);
}

/// <summary>Gives the texts, and nothing after its end. A writer has no business with the other members.</summary>
internal sealed class FakeChunk(Row[] rows) : RawChunk
{
    private bool _disposed;

    public static FakeChunk Of(params Row[] rows) =>
        new(rows)
        {
            Layer = 0,
            Sequence = 0,
            Count = rows.Length,
            IsLast = true,
            Encoding = GeometryEncoding.Wkb,
        };

    public override ReadOnlySpan<int> Offsets => throw new NotSupportedException();
    public override ReadOnlySpan<byte> Data => throw new NotSupportedException();
    public override ReadOnlySpan<int> Rules => throw new NotSupportedException();
    public override ReadOnlySpan<UInt128> Keys => throw new NotSupportedException();

    public override bool TryValue(int row, int column, out ReadOnlySpan<byte> text)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        text = rows[row].Texts[column];
        return rows[row].Texts[column] is not null;
    }

    public override void Dispose() => _disposed = true;
}

/// <summary>
/// The shapes of the rows as the decoder gives them. <see cref="Xy"/> holds no number: a writer must take
/// <see cref="Answer"/>, the numbers in the CRS of the answer.
/// </summary>
internal sealed class FakeBatch : GeometryBatch
{
    private readonly int[] _sourceRow;
    private readonly GeometryKind[] _kinds;
    private readonly int[] _firstPart;
    private readonly int[] _firstRing;
    private readonly int[] _firstVertex;
    private readonly double[] _stored;

    public FakeBatch(Row[] rows)
    {
        var shapes = rows.SelectMany(
                (row, index) =>
                    (row.Shapes is [] ? [new Shape(GeometryKind.Empty, [])] : row.Shapes).Select(shape =>
                        (index, shape)
                    )
            )
            .ToArray();
        var parts = shapes.SelectMany(item => item.shape.Parts).ToArray();
        var rings = parts.SelectMany(part => part).ToArray();
        _sourceRow = [.. shapes.Select(item => item.index)];
        _kinds = [.. shapes.Select(item => item.shape.Kind)];
        _firstPart = Positions(shapes.Select(item => item.shape.Parts.Length));
        _firstRing = Positions(parts.Select(part => part.Length));
        _firstVertex = Positions(rings.Select(ring => ring.Length / 2));
        Answer = [.. rings.SelectMany(ring => ring)];
        _stored = [.. Answer.Select(_ => double.NaN)];
    }

    public double[] Answer { get; }

    public override int FeatureCount => _kinds.Length;
    public override ReadOnlySpan<int> SourceRow => _sourceRow;
    public override ReadOnlySpan<GeometryKind> Kinds => _kinds;
    public override ReadOnlySpan<int> Rules => throw new NotSupportedException();
    public override ReadOnlySpan<int> FirstPart => _firstPart;
    public override ReadOnlySpan<int> FirstRing => _firstRing;
    public override ReadOnlySpan<int> FirstVertex => _firstVertex;
    public override ReadOnlySpan<double> Xy => _stored;

    public override void Dispose() { }

    private static int[] Positions(IEnumerable<int> lengths)
    {
        var sum = 0;
        return [0, .. lengths.Select(length => sum += length)];
    }
}
