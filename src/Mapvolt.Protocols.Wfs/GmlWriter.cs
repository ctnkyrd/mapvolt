using System.Buffers;
using System.Globalization;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Writes a page as GML 3.2. One object per page.</summary>
internal sealed class GmlWriter(PageLayout layout) : IPageWriter
{
    private const string Prefix = FeatureTypes.Prefix;

    /// <summary>ASCII that is the same in XML. Everything else is looked at character by character.</summary>
    private static readonly SearchValues<byte> _plain = SearchValues.Create([
        (byte)'\t',
        (byte)'\n',
        .. Enumerable.Range(' ', 0x7F - ' ').Select(c => (byte)c).Except("&<>\""u8.ToArray()),
    ]);

    private readonly byte[] _type = Encoding.UTF8.GetBytes($"{Prefix}:{layout.Layer.Definition.Name}");
    private readonly Element[] _columns = [.. layout.Columns.Select(column => new Element(column.Name))];
    private readonly Element? _geometry = layout.HasGeometry ? new(layout.Layer.Facts.GeometryColumn!) : null;
    private readonly byte[] _system = Encoding.UTF8.GetBytes(layout.Crs.Name);
    private readonly long _scale = PageParts.Scale(layout);
    private readonly int[] _misfits = new int[layout.Columns.Length]; // one for the page, none for a value

    public string ContentType => OutputFormats.Gml;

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
            body.Write("<wfs:member><"u8);
            body.Write(_type);
            body.Write(" gml:id=\""u8);
            FeatureId.Write(layout.Layer, rows, row, body);
            body.Write("\">"u8);
            WriteValues(rows, row, body);
            if (_geometry is not null && !shape.IsEmpty)
            {
                body.Write(_geometry.Start);
                WriteGeometry(rows, row, shape, body);
                body.Write(_geometry.End);
            }
            body.Write("</"u8);
            body.Write(_type);
            body.Write("></wfs:member>\n"u8);
        }
    }

    public void WriteHead(int returned, bool more, IBufferWriter<byte> start) =>
        WriteHead(PageParts.Matched(layout, returned, more), returned, more ? layout.Next : null, start);

    public void WriteEnd(bool more, IBufferWriter<byte> end) => end.Write("</wfs:FeatureCollection>\n"u8);

    /// <summary>The whole answer of RESULTTYPE=hits.</summary>
    public void WriteHits(long matched, IBufferWriter<byte> output)
    {
        WriteHead(matched, returned: 0, matched > layout.StartIndex ? layout.Next : null, output);
        WriteEnd(more: false, output);
    }

    private void WriteHead(long? matched, int returned, string? next, IBufferWriter<byte> output)
    {
        const string wfs = "http://www.opengis.net/wfs/2.0";
        output.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<wfs:FeatureCollection"u8);
        WriteAttribute("xmlns:wfs", wfs, output);
        WriteAttribute("xmlns:gml", "http://www.opengis.net/gml/3.2", output);
        WriteAttribute("xmlns:xsi", "http://www.w3.org/2001/XMLSchema-instance", output);
        WriteAttribute($"xmlns:{Prefix}", layout.Namespace, output);
        WriteAttribute(
            "xsi:schemaLocation",
            $"{layout.Namespace} {layout.SchemaAddress} {wfs} http://schemas.opengis.net/wfs/2.0/wfs.xsd",
            output
        );
        WriteAttribute("timeStamp", PageParts.TimeStamp(layout), output);
        WriteAttribute("numberMatched", matched?.ToString(CultureInfo.InvariantCulture) ?? "unknown", output);
        WriteAttribute("numberReturned", returned.ToString(CultureInfo.InvariantCulture), output);
        WriteAttribute("next", next, output);
        WriteAttribute("previous", layout.Previous, output);
        output.Write(">\n"u8);
    }

    private static void WriteAttribute(string name, string? value, IBufferWriter<byte> output)
    {
        if (value is null)
        {
            return;
        }
        output.Write(Encoding.UTF8.GetBytes($" {name}=\""));
        WriteText(Encoding.UTF8.GetBytes(value), isAttribute: true, output);
        output.Write("\""u8);
    }

    private void WriteValues(RawChunk rows, int row, IBufferWriter<byte> output)
    {
        for (var i = 0; i < _columns.Length; i++)
        {
            if (!rows.TryValue(row, layout.Layer.Facts.Key.Length + i, out var text))
            {
                continue;
            }
            var type = layout.Columns[i].Type;
            if (type is AttributeType.Decimal or AttributeType.Double && ValueForms.IsWord(text))
            {
                if (type == AttributeType.Decimal)
                {
                    continue; // xsd:decimal has no word for it
                }
                text =
                    text.SequenceEqual("Infinity"u8) ? "INF"u8
                    : text.SequenceEqual("-Infinity"u8) ? "-INF"u8
                    : text;
            }
            else if (type != AttributeType.Json && !ValueForms.Fits(type, text))
            {
                _misfits[i]++;
                continue; // minOccurs="0": a typed element never holds text of another form
            }
            output.Write(_columns[i].Start);
            WriteText(text, isAttribute: false, output);
            output.Write(_columns[i].End);
        }
    }

    private void WriteGeometry(RawChunk rows, int row, RowShapes shape, IBufferWriter<byte> output)
    {
        var first = shape.FirstPart;
        if (!layout.Layer.Facts.Multi && shape.EndPart - first == 1)
        {
            WritePart(rows, row, shape, first, number: 0, output);
            return;
        }
        var kind = shape.IsMixed ? GeometryKind.Empty : shape.KindOf(first);
        var name = kind switch
        {
            GeometryKind.Point => "MultiPoint"u8,
            GeometryKind.Line => "MultiCurve"u8,
            GeometryKind.Polygon => "MultiSurface"u8,
            _ => "MultiGeometry"u8,
        };
        var member = kind switch
        {
            GeometryKind.Point => "pointMember"u8,
            GeometryKind.Line => "curveMember"u8,
            GeometryKind.Polygon => "surfaceMember"u8,
            _ => "geometryMember"u8,
        };
        WriteStart(rows, row, name, number: 0, output);
        for (var part = first; part < shape.EndPart; part++)
        {
            WriteTag("<gml:"u8, member, output);
            WritePart(rows, row, shape, part, part - first + 1, output);
            WriteTag("</gml:"u8, member, output);
        }
        WriteTag("</gml:"u8, name, output);
    }

    private void WritePart(RawChunk rows, int row, RowShapes shape, int part, int number, IBufferWriter<byte> output)
    {
        var kind = shape.KindOf(part);
        var name = kind switch
        {
            GeometryKind.Point => "Point"u8,
            GeometryKind.Line => "LineString"u8,
            _ => "Polygon"u8,
        };
        WriteStart(rows, row, name, number, output);
        var first = shape.FirstRing(part);
        if (kind != GeometryKind.Polygon)
        {
            WritePositions(kind == GeometryKind.Point ? "pos"u8 : "posList"u8, shape.Ring(first), output);
        }
        else
        {
            for (var ring = first; ring < shape.FirstRing(part + 1); ring++)
            {
                var side = ring == first ? "exterior"u8 : "interior"u8;
                WriteTag("<gml:"u8, side, output);
                output.Write("<gml:LinearRing>"u8);
                WritePositions("posList"u8, shape.Ring(ring), output);
                output.Write("</gml:LinearRing>"u8);
                WriteTag("</gml:"u8, side, output);
            }
        }
        WriteTag("</gml:"u8, name, output);
    }

    /// <param name="number">0: the outer geometry, the only one that names the system.</param>
    private void WriteStart(RawChunk rows, int row, ReadOnlySpan<byte> name, int number, IBufferWriter<byte> output)
    {
        output.Write("<gml:"u8);
        output.Write(name);
        output.Write(" gml:id=\""u8);
        FeatureId.Write(layout.Layer, rows, row, output);
        output.Write(".g"u8);
        if (number > 0)
        {
            output.Write("."u8);
            number.TryFormat(output.GetSpan(10), out var length, default, CultureInfo.InvariantCulture);
            output.Advance(length);
        }
        else
        {
            output.Write("\" srsName=\""u8);
            WriteText(_system, isAttribute: true, output);
        }
        output.Write("\">"u8);
    }

    private static void WriteTag(ReadOnlySpan<byte> start, ReadOnlySpan<byte> name, IBufferWriter<byte> output)
    {
        output.Write(start);
        output.Write(name);
        output.Write(">"u8);
    }

    private void WritePositions(ReadOnlySpan<byte> name, ReadOnlySpan<double> xy, IBufferWriter<byte> output)
    {
        WriteTag("<gml:"u8, name, output);
        for (var i = 0; i < xy.Length; i += 2)
        {
            if (i > 0)
            {
                output.Write(" "u8);
            }
            WritePosition(xy[i], xy[i + 1], output);
        }
        WriteTag("</gml:"u8, name, output);
    }

    /// <summary>The only place of WFS that swaps the axes.</summary>
    private void WritePosition(double east, double north, IBufferWriter<byte> output)
    {
        var (first, second) = layout.Crs.NorthFirst ? (north, east) : (east, north);
        PageParts.WriteNumber(first, _scale, output);
        output.Write(" "u8);
        PageParts.WriteNumber(second, _scale, output);
    }

    /// <summary>U+FFFD stands for broken UTF-8 and for what XML 1.0 cannot hold.</summary>
    public static void WriteText(ReadOnlySpan<byte> utf8, bool isAttribute, IBufferWriter<byte> output)
    {
        var written = 0;
        for (var at = 0; ; )
        {
            var skip = utf8[at..].IndexOfAnyExcept(_plain);
            if (skip < 0)
            {
                break;
            }
            at += skip;
            var isBroken = Rune.DecodeFromUtf8(utf8[at..], out var rune, out var length) != OperationStatus.Done;
            var code = rune.Value switch
            {
                '&' => "&amp;"u8,
                '<' => "&lt;"u8,
                '>' => "&gt;"u8,
                '"' when isAttribute => "&quot;"u8,
                '\r' => "&#xD;"u8, // a parser would turn it into a line feed
                < ' ' or 0xFFFE or 0xFFFF => "�"u8,
                _ when isBroken => "�"u8,
                _ => default,
            };
            if (!code.IsEmpty)
            {
                output.Write(utf8[written..at]);
                output.Write(code);
                written = at + length;
            }
            at += length;
        }
        output.Write(utf8[written..]);
    }

    private sealed class Element(string column)
    {
        public byte[] Start { get; } = Encoding.UTF8.GetBytes($"<{Prefix}:{XmlNames.Escape(column)}>");
        public byte[] End { get; } = Encoding.UTF8.GetBytes($"</{Prefix}:{XmlNames.Escape(column)}>");
    }
}
