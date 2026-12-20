using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Writes a page as GeoJSON. One object per page.</summary>
internal sealed class GeoJsonWriter(PageLayout layout) : IPageWriter
{
    private readonly byte[][] _names = [.. layout.Columns.Select((column, i) => MemberName(column.Name, i))];
    private readonly long _scale = PageParts.Scale(layout);
    private readonly int[] _misfits = new int[layout.Columns.Length]; // one for the page, none for a value
    private bool _hasRows;

    public string ContentType => OutputFormats.GeoJson;

    public ReadOnlySpan<int> Misfits => _misfits;

    public void WriteBatch(
        RawChunk rows,
        int count,
        GeometryBatch shapes,
        ReadOnlySpan<double> xy,
        IBufferWriter<byte> body
    )
    {
        var shape = new RowShapes(shapes, xy);
        for (var row = 0; row < count; row++)
        {
            shape.MoveTo(row);
            body.Write(_hasRows ? ",\n{\"type\":\"Feature\",\"id\":\""u8 : "{\"type\":\"Feature\",\"id\":\""u8);
            _hasRows = true;
            FeatureId.Write(layout.Layer, rows, row, body); // needs no escape
            body.Write("\",\"geometry\":"u8);
            if (layout.HasGeometry && !shape.IsEmpty)
            {
                WriteGeometry(shape, body);
            }
            else
            {
                body.Write("null"u8);
            }
            body.Write(",\"properties\":{"u8);
            WriteValues(rows, row, body);
            body.Write("}}"u8);
        }
    }

    public void WriteHead(int returned, bool more, IBufferWriter<byte> start) =>
        WriteHead(PageParts.Matched(layout, returned, more), returned, more ? layout.Next : null, start);

    public void WriteEnd(bool more, IBufferWriter<byte> end) => end.Write(_hasRows ? "\n]}\n"u8 : "]}\n"u8);

    /// <summary>The whole answer of RESULTTYPE=hits.</summary>
    public void WriteHits(long matched, IBufferWriter<byte> output)
    {
        WriteHead(matched, returned: 0, matched > layout.StartIndex ? layout.Next : null, output);
        WriteEnd(more: false, output);
    }

    private void WriteHead(long? matched, int returned, string? next, IBufferWriter<byte> output)
    {
        output.Write("{\"type\":\"FeatureCollection\""u8);
        if (matched is not null)
        {
            WriteAscii($",\"numberMatched\":{matched}", output);
        }
        WriteAscii(
            $",\"numberReturned\":{returned},\"timeStamp\":\"{PageParts.TimeStamp(layout)}\",\"links\":[",
            output
        );
        if (next is not null)
        {
            WriteAscii($"{{\"rel\":\"next\",\"type\":\"{ContentType}\",\"href\":", output);
            WriteString(Encoding.UTF8.GetBytes(next), output);
            output.Write("}"u8);
        }
        output.Write("]"u8);
        // OpenLayers takes the system from here. Without it a reader of RFC 7946 expects longitude and latitude.
        var system = layout.Crs.Crs.Id;
        if (!CrsNames.IsWgs84(system))
        {
            WriteAscii(
                $",\"crs\":{{\"type\":\"name\",\"properties\":{{\"name\":\"{CrsNames.Urn(system)}\"}}}}",
                output
            );
        }
        output.Write(",\"features\":[\n"u8);
    }

    private static void WriteAscii(FormattableString text, IBufferWriter<byte> output) =>
        output.Write(Encoding.ASCII.GetBytes(text.ToString(CultureInfo.InvariantCulture)));

    private void WriteValues(RawChunk rows, int row, IBufferWriter<byte> output)
    {
        for (var i = 0; i < _names.Length; i++)
        {
            output.Write(_names[i]);
            if (!rows.TryValue(row, layout.Layer.Facts.Key.Length + i, out var text))
            {
                output.Write("null"u8);
                continue;
            }
            WriteValue(i, layout.Columns[i].Type, text, output);
        }
    }

    /// <summary>
    /// As its type only if the whole text has the form of the type. Otherwise null, or for Json a string, and the
    /// writer counts it.
    /// </summary>
    private void WriteValue(int column, AttributeType type, ReadOnlySpan<byte> text, IBufferWriter<byte> output)
    {
        if (type is AttributeType.Decimal or AttributeType.Double && ValueForms.IsWord(text))
        {
            output.Write("null"u8);
        }
        else if (ValueForms.Fits(type, text))
        {
            if (
                type
                is AttributeType.Boolean
                    or AttributeType.Int32
                    or AttributeType.Int64
                    or AttributeType.Decimal
                    or AttributeType.Double
                    or AttributeType.Json
            )
            {
                output.Write(text);
            }
            else
            {
                WriteString(text, output);
            }
        }
        else
        {
            _misfits[column]++;
            if (type == AttributeType.Json)
            {
                WriteString(text, output);
            }
            else
            {
                output.Write("null"u8);
            }
        }
    }

    private void WriteGeometry(RowShapes shape, IBufferWriter<byte> output)
    {
        var first = shape.FirstPart;
        if (shape.IsMixed)
        {
            output.Write("{\"type\":\"GeometryCollection\",\"geometries\":["u8);
            for (var part = first; part < shape.EndPart; part++)
            {
                WriteComma(part > first, output);
                WriteSingle(shape, part, output);
            }
            output.Write("]}"u8);
        }
        else if (layout.Layer.Facts.Multi || shape.EndPart - first > 1)
        {
            output.Write("{\"type\":\"Multi"u8);
            output.Write(TypeOf(shape.KindOf(first)));
            output.Write("\",\"coordinates\":["u8);
            for (var part = first; part < shape.EndPart; part++)
            {
                WriteComma(part > first, output);
                WriteCoordinates(shape, part, output);
            }
            output.Write("]}"u8);
        }
        else
        {
            WriteSingle(shape, first, output);
        }
    }

    private void WriteSingle(RowShapes shape, int part, IBufferWriter<byte> output)
    {
        output.Write("{\"type\":\""u8);
        output.Write(TypeOf(shape.KindOf(part)));
        output.Write("\",\"coordinates\":"u8);
        WriteCoordinates(shape, part, output);
        output.Write("}"u8);
    }

    private static ReadOnlySpan<byte> TypeOf(GeometryKind kind) =>
        kind switch
        {
            GeometryKind.Point => "Point"u8,
            GeometryKind.Line => "LineString"u8,
            _ => "Polygon"u8,
        };

    /// <summary>A position for a point, a list of positions for a line, a list of rings for a polygon.</summary>
    private void WriteCoordinates(RowShapes shape, int part, IBufferWriter<byte> output)
    {
        var first = shape.FirstRing(part);
        switch (shape.KindOf(part))
        {
            case GeometryKind.Point:
                WritePosition(shape.Ring(first), output);
                break;
            case GeometryKind.Line:
                WritePositions(shape.Ring(first), output);
                break;
            default:
                output.Write("["u8);
                for (var ring = first; ring < shape.FirstRing(part + 1); ring++)
                {
                    WriteComma(ring > first, output);
                    WritePositions(shape.Ring(ring), output);
                }
                output.Write("]"u8);
                break;
        }
    }

    private void WritePositions(ReadOnlySpan<double> xy, IBufferWriter<byte> output)
    {
        output.Write("["u8);
        for (var i = 0; i < xy.Length; i += 2)
        {
            WriteComma(i > 0, output);
            WritePosition(xy[i..], output);
        }
        output.Write("]"u8);
    }

    /// <summary>Always east first, whatever name of the system the client wrote (RFC 7946, 3.1.1).</summary>
    private void WritePosition(ReadOnlySpan<double> xy, IBufferWriter<byte> output)
    {
        output.Write("["u8);
        PageParts.WriteNumber(xy[0], _scale, output);
        output.Write(","u8);
        PageParts.WriteNumber(xy[1], _scale, output);
        output.Write("]"u8);
    }

    private static void WriteComma(bool isNeeded, IBufferWriter<byte> output)
    {
        if (isNeeded)
        {
            output.Write(","u8);
        }
    }

    private static byte[] MemberName(string column, int index)
    {
        var name = new ArrayBufferWriter<byte>();
        WriteComma(index > 0, name);
        WriteString(Encoding.UTF8.GetBytes(column), name);
        name.Write(":"u8);
        return name.WrittenSpan.ToArray();
    }

    private static void WriteString(ReadOnlySpan<byte> utf8, IBufferWriter<byte> output)
    {
        const int longest = 6; // \u0001 for one byte
        output.Write("\""u8);
        while (!utf8.IsEmpty)
        {
            var target = output.GetSpan(longest * Math.Min(utf8.Length, 4096 / longest));
            JavaScriptEncoder.UnsafeRelaxedJsonEscaping.EncodeUtf8(utf8, target, out var read, out var written);
            output.Advance(written);
            utf8 = utf8[read..];
        }
        output.Write("\""u8);
    }
}
