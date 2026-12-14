using System.Collections.Immutable;
using System.Text;
using System.Xml;
using Mapvolt.Core;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wms;

/// <summary>Writes the Capabilities of WMS 1.3.0. The order of the elements is that of capabilities_1_3_0.xsd.</summary>
internal static class Capabilities130
{
    private const string Wms = "http://www.opengis.net/wms";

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
        using var buffer = new MemoryStream();
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true };
        using (var xml = XmlWriter.Create(buffer, settings))
        {
            // OGC 06-042, 6.3.3: the address of an operation ends with a question mark.
            var operations = RequestText.ForXml(address) + "/wms?";

            xml.WriteStartDocument();
            xml.WriteStartElement("WMS_Capabilities", Wms);
            xml.WriteAttributeString("version", "1.3.0");
            xml.WriteAttributeString("xmlns", "xlink", null, XmlNames.XLink);
            xml.WriteAttributeString(
                "xsi",
                "schemaLocation",
                XmlNames.Instance,
                $"{Wms} http://schemas.opengis.net/wms/1.3.0/capabilities_1_3_0.xsd"
            );

            xml.WriteStartElement("Service", Wms);
            Text(xml, "Name", "WMS");
            Text(xml, "Title", content.Title);
            OnlineResource(xml, RequestText.ForXml(address) + "/");
            Text(xml, "LayerLimit", XmlConvert.ToString(GetMapReader.LayerLimit));
            Text(xml, "MaxWidth", XmlConvert.ToString(content.PictureSide));
            Text(xml, "MaxHeight", XmlConvert.ToString(content.PictureSide));
            xml.WriteEndElement();

            xml.WriteStartElement("Capability", Wms);
            xml.WriteStartElement("Request", Wms);
            Operation(xml, "GetCapabilities", "text/xml", operations);
            Operation(xml, "GetMap", GetMapReader.Png, operations);
            xml.WriteEndElement();
            xml.WriteStartElement("Exception", Wms);
            Text(xml, "Format", "XML");
            xml.WriteEndElement();

            // The root has no name: it is a heading and cannot be drawn (7.2.4.6.3). Its CRSs and boxes are inherited.
            xml.WriteStartElement("Layer", Wms);
            xml.WriteAttributeString("queryable", "0");
            Text(xml, "Title", content.Title);
            CrsAndBoxes(xml, content.Crs, root);

            // The cuts. The writer has not yet written the line break before the next element, so each piece starts with it.
            xml.Flush();
            if (places is null)
            {
                return buffer.ToArray();
            }
            places.Add((int)buffer.Length);
            foreach (var layer in content.Layers)
            {
                Layer(xml, content.Crs, layer);
                xml.Flush();
                places.Add((int)buffer.Length);
            }
            xml.WriteEndElement();

            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        return buffer.ToArray();
    }

    private static void Layer(XmlWriter xml, ImmutableArray<Crs> published, OfferedLayer layer)
    {
        xml.WriteStartElement("Layer", Wms);
        xml.WriteAttributeString("queryable", "0");
        Text(xml, "Name", layer.Definition.Name);
        Text(xml, "Title", layer.Definition.Title);
        if (layer.Definition.Abstract.Length > 0)
        {
            Text(xml, "Abstract", layer.Definition.Abstract);
        }
        // Inherited from the root as well; repeated for clients that read only the layer itself.
        CrsAndBoxes(xml, published, layer.Extent);
        foreach (var style in layer.Styles)
        {
            xml.WriteStartElement("Style", Wms);
            Text(xml, "Name", style.Name);
            Text(xml, "Title", style.Name);
            xml.WriteEndElement();
        }
        var (from, to) = Capabilities.ScaleRange(layer.Styles);
        if (from > 0)
        {
            Text(xml, "MinScaleDenominator", XmlConvert.ToString(from));
        }
        if (to < double.MaxValue)
        {
            Text(xml, "MaxScaleDenominator", XmlConvert.ToString(to));
        }
        xml.WriteEndElement();
    }

    private static void CrsAndBoxes(XmlWriter xml, ImmutableArray<Crs> published, LayerExtent extent)
    {
        foreach (var crs in published)
        {
            Text(xml, "CRS", crs.Id);
        }
        xml.WriteStartElement("EX_GeographicBoundingBox", Wms);
        Text(xml, "westBoundLongitude", XmlConvert.ToString(extent.Geographic.MinX));
        Text(xml, "eastBoundLongitude", XmlConvert.ToString(extent.Geographic.MaxX));
        Text(xml, "southBoundLatitude", XmlConvert.ToString(extent.Geographic.MinY));
        Text(xml, "northBoundLatitude", XmlConvert.ToString(extent.Geographic.MaxY));
        xml.WriteEndElement();
        foreach (var (crs, east) in extent.Published)
        {
            var box = AxisOrder.Write(east, crs, WmsVersion.V130);
            xml.WriteStartElement("BoundingBox", Wms);
            xml.WriteAttributeString("CRS", crs.Id);
            xml.WriteAttributeString("minx", XmlConvert.ToString(box.MinFirst));
            xml.WriteAttributeString("miny", XmlConvert.ToString(box.MinSecond));
            xml.WriteAttributeString("maxx", XmlConvert.ToString(box.MaxFirst));
            xml.WriteAttributeString("maxy", XmlConvert.ToString(box.MaxSecond));
            xml.WriteEndElement();
        }
    }

    private static void Operation(XmlWriter xml, string name, string format, string address)
    {
        xml.WriteStartElement(name, Wms);
        Text(xml, "Format", format);
        xml.WriteStartElement("DCPType", Wms);
        xml.WriteStartElement("HTTP", Wms);
        xml.WriteStartElement("Get", Wms);
        OnlineResource(xml, address);
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    private static void OnlineResource(XmlWriter xml, string address)
    {
        xml.WriteStartElement("OnlineResource", Wms);
        xml.WriteAttributeString("xlink", "type", XmlNames.XLink, "simple");
        xml.WriteAttributeString("xlink", "href", XmlNames.XLink, address);
        xml.WriteEndElement();
    }

    private static void Text(XmlWriter xml, string name, string text) =>
        xml.WriteElementString(name, Wms, RequestText.ForXml(text));
}
