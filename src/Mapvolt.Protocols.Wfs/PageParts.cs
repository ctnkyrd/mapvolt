using System.Buffers;
using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>What both writers need and what is the same in both formats.</summary>
internal static class PageParts
{
    /// <summary>The number of features that match the request. Null: the page does not tell.</summary>
    public static long? Matched(PageLayout layout, int returned, bool more) =>
        more || (returned == 0 && layout.StartIndex > 0) ? null : layout.StartIndex + returned;

    /// <summary>Cut to whole seconds, so it is never in the future.</summary>
    public static string TimeStamp(PageLayout layout) =>
        layout.Time.UtcDateTime.ToString("s", CultureInfo.InvariantCulture) + "Z";

    /// <summary>Projected numbers are rounded to one part in this many. 0: the numbers of the table, not rounded.</summary>
    public static long Scale(PageLayout layout)
    {
        var (table, answer) = (layout.Layer.Facts.Crs, layout.Crs.Crs);
        return table.Id == answer.Id || (CrsNames.IsWgs84(table.Id) && CrsNames.IsWgs84(answer.Id)) ? 0
            : answer.IsGeographic ? 1_000_000_000
            : 10_000;
    }

    /// <summary>False: one of the words NaN, Infinity and -Infinity of PostgreSQL.</summary>
    public static bool IsNumber(ReadOnlySpan<byte> text) => !text.EndsWith("NaN"u8) && !text.EndsWith("Infinity"u8);

    /// <summary>A coordinate. A rounded one has no zeros at its end and never an exponent.</summary>
    public static void WriteNumber(double value, long scale, IBufferWriter<byte> output)
    {
        var text = output.GetSpan(32);
        if (scale == 0)
        {
            value.TryFormat(text, out var all, default, CultureInfo.InvariantCulture);
            output.Advance(all);
            return;
        }
        var scaled = checked((long)Math.Round(value * scale)); // NaN is an error here, not a wrong place
        var (whole, rest) = Math.DivRem(Math.Abs(scaled), scale);
        var length = 0;
        if (scaled < 0)
        {
            text[length++] = (byte)'-';
        }
        whole.TryFormat(text[length..], out var digits, default, CultureInfo.InvariantCulture);
        length += digits;
        if (rest > 0)
        {
            // The 1 in front keeps the zeros after the point, and the point takes its place.
            (rest + scale).TryFormat(text[length..], out digits, default, CultureInfo.InvariantCulture);
            text[length] = (byte)'.';
            length = text[..(length + digits)].LastIndexOfAnyExcept((byte)'0') + 1;
        }
        output.Advance(length);
    }
}

/// <summary>The shapes of a batch, one row after the other. The parts of a row follow each other through all kinds.</summary>
internal ref struct RowShapes(GeometryBatch batch, ReadOnlySpan<double> xy)
{
    private readonly ReadOnlySpan<int> _sourceRow = batch.SourceRow;
    private readonly ReadOnlySpan<GeometryKind> _kinds = batch.Kinds;
    private readonly ReadOnlySpan<int> _firstPart = batch.FirstPart;
    private readonly ReadOnlySpan<int> _firstRing = batch.FirstRing;
    private readonly ReadOnlySpan<int> _firstVertex = batch.FirstVertex;
    private readonly ReadOnlySpan<double> _xy = xy;
    private int _first;
    private int _end;

    public readonly int FirstPart => _firstPart[_first];
    public readonly int EndPart => _firstPart[_end];
    public readonly bool IsEmpty => FirstPart == EndPart;

    /// <summary>The decoder gives one shape per kind, so two shapes are a collection of two kinds.</summary>
    public readonly bool IsMixed => _end - _first > 1;

    public void MoveTo(int row)
    {
        _first = _end;
        while (_end < _sourceRow.Length && _sourceRow[_end] == row)
        {
            _end++;
        }
    }

    public readonly GeometryKind KindOf(int part)
    {
        var shape = _first;
        while (_firstPart[shape + 1] <= part)
        {
            shape++;
        }
        return _kinds[shape];
    }

    public readonly int FirstRing(int part) => _firstRing[part];

    /// <summary>x0, y0, x1, y1 and so on, east first.</summary>
    public readonly ReadOnlySpan<double> Ring(int ring) => _xy[(_firstVertex[ring] * 2)..(_firstVertex[ring + 1] * 2)];
}
