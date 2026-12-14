using System.Collections.Immutable;
using System.Text;
using System.Xml;
using Mapvolt.Core;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wms;

/// <summary>
/// Writes the Capabilities of WMS 1.1.1 (OGC 01-068r3, 7.1.4). The order of the elements is that of the DTD.
/// The document has no namespace. The DTD allows xmlns:xlink only on OnlineResource, not on the root.
/// </summary>
internal static class Capabilities111
{
    /// <summary>OGC 01-068r3, 6.5.3, table 3.</summary>
    public const string ContentType = "application/vnd.ogc.wms_xml";

    public const string PlainXml = "text/xml";

    /// <summary>The start of the document, up to the first layer below the root. It holds every address.</summary>
    /// <param name="root">The box around the layers that this document will have.</param>
    public static byte[] Head(Capabilities content, string address, LayerExtent root) =>
        Write(content, address, root, places: null);

    /// <summary>The rest for a client that sees everything. It holds no address and no box of the root.</summary>
    public static SharedLayers Layers(Capabilities content)
    {
        var places = new List<int>();
        var bytes = Write(content, "", WmsExtents.Around([], content.Crs), places);
        return new SharedLayers(bytes, [.. places]);
    }

    /// <param name="places">Gets the places of <see cref="SharedLayers"/>. Null: only the start is written.</param>
    private static byte[] Write(Capabilities content, string address, LayerExtent root, List<int>? places)
    {
        // Only names of EPSG: CRS:84 came with 1.3.0.
        var published = content.Crs.Where(IsSrs).ToImmutableArray();
        using var buffer = new MemoryStream();
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true };
        using (var xml = XmlWriter.Create(buffer, settings))
        {
            // The address of an operation ends with a question mark, as in 1.3.0.
            var operations = RequestText.ForXml(address) + "/wms?";

            xml.WriteStartDocument();
            // At OGC, never at our own address: a wrong proxy setting would make the document unreadable.
            xml.WriteDocType(
                "WMT_MS_Capabilities",
                null,
                "http://schemas.opengis.net/wms/1.1.1/WMS_MS_Capabilities.dtd",
                null
            );
            xml.WriteStartElement("WMT_MS_Capabilities");
            xml.WriteAttributeString("version", "1.1.1");

            xml.WriteStartElement("Service");
            Text(xml, "Name", "OGC:WMS");
            Text(xml, "Title", content.Title);
            OnlineResource(xml, RequestText.ForXml(address) + "/");
            xml.WriteEndElement();

            xml.WriteStartElement("Capability");
            xml.WriteStartElement("Request");
            Operation(xml, "GetCapabilities", operations, ContentType, PlainXml);
            Operation(xml, "GetMap", operations, GetMapReader.Png);
            xml.WriteEndElement();
            xml.WriteStartElement("Exception");
            Text(xml, "Format", ServiceExceptionReport.ContentType(WmsVersion.V111));
            xml.WriteEndElement();

            // Without a name, so it cannot be drawn. Its SRSs and boxes are inherited.
            xml.WriteStartElement("Layer");
            xml.WriteAttributeString("queryable", "0");
            Text(xml, "Title", content.Title);
            SrsAndBoxes(xml, published, root);

            // The cuts. The writer has not yet written the line break before the next element, so each piece starts with it.
            xml.Flush();
            if (places is null)
            {
                return buffer.ToArray();
            }
            places.Add((int)buffer.Length);
            foreach (var layer in content.Layers)
            {
                Layer(xml, published, layer);
                xml.Flush();
                places.Add((int)buffer.Length);
            }
            xml.WriteEndElement();

            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        return buffer.ToArray();
    }

    private static bool IsSrs(Crs crs) => crs.Id.StartsWith("EPSG:", StringComparison.Ordinal);

    private static void Layer(XmlWriter xml, ImmutableArray<Crs> published, OfferedLayer layer)
    {
        xml.WriteStartElement("Layer");
        xml.WriteAttributeString("queryable", "0");
        Text(xml, "Name", layer.Definition.Name);
        Text(xml, "Title", layer.Definition.Title);
        if (layer.Definition.Abstract.Length > 0)
        {
            Text(xml, "Abstract", layer.Definition.Abstract);
        }
        SrsAndBoxes(xml, published, layer.Extent);
        foreach (var style in layer.Styles)
        {
            xml.WriteStartElement("Style");
            Text(xml, "Name", style.Name);
            Text(xml, "Title", style.Name);
            xml.WriteEndElement();
        }
        // "max" is required, and there is no agreed value for "no limit". Such a layer gets no hint at all.
        var (from, to) = Capabilities.ScaleRange(layer.Styles);
        if (to < double.MaxValue)
        {
            xml.WriteStartElement("ScaleHint");
            xml.WriteAttributeString("min", XmlConvert.ToString(MapScale.PixelDiagonal(from)));
            xml.WriteAttributeString("max", XmlConvert.ToString(MapScale.PixelDiagonal(to)));
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
    }

    private static void SrsAndBoxes(XmlWriter xml, ImmutableArray<Crs> published, LayerExtent extent)
    {
        foreach (var crs in published)
        {
            Text(xml, "SRS", crs.Id);
        }
        // Degrees, longitude first (7.1.4.5.6).
        xml.WriteStartElement("LatLonBoundingBox");
        Sides(
            xml,
            new AxisBox(extent.Geographic.MinX, extent.Geographic.MinY, extent.Geographic.MaxX, extent.Geographic.MaxY)
        );
        xml.WriteEndElement();
        foreach (var (crs, east) in extent.Published.Where(box => IsSrs(box.Crs)))
        {
            xml.WriteStartElement("BoundingBox");
            xml.WriteAttributeString("SRS", crs.Id);
            Sides(xml, AxisOrder.Write(east, crs, WmsVersion.V111));
            xml.WriteEndElement();
        }
    }

    private static void Sides(XmlWriter xml, AxisBox box)
    {
        xml.WriteAttributeString("minx", XmlConvert.ToString(box.MinFirst));
        xml.WriteAttributeString("miny", XmlConvert.ToString(box.MinSecond));
        xml.WriteAttributeString("maxx", XmlConvert.ToString(box.MaxFirst));
        xml.WriteAttributeString("maxy", XmlConvert.ToString(box.MaxSecond));
    }

    private static void Operation(XmlWriter xml, string name, string address, params string[] formats)
    {
        xml.WriteStartElement(name);
        foreach (var format in formats)
        {
            Text(xml, "Format", format);
        }
        xml.WriteStartElement("DCPType");
        xml.WriteStartElement("HTTP");
        xml.WriteStartElement("Get");
        OnlineResource(xml, address);
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    private static void OnlineResource(XmlWriter xml, string address)
    {
        xml.WriteStartElement("OnlineResource");
        xml.WriteAttributeString("xmlns", "xlink", null, XmlNames.XLink);
        xml.WriteAttributeString("xlink", "type", XmlNames.XLink, "simple");
        xml.WriteAttributeString("xlink", "href", XmlNames.XLink, address);
        xml.WriteEndElement();
    }

    private static void Text(XmlWriter xml, string name, string text) =>
        xml.WriteElementString(name, RequestText.ForXml(text));
}
