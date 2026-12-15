using System.Globalization;
using System.Text;
using System.Xml;
using Mapvolt.Core;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// The document of OGC 09-025r2 and 09-026r2. Clients search the text for names with their prefix, so the prefixes
/// are fixed. Nothing is claimed that does not work.
/// </summary>
internal static class CapabilitiesWriter
{
    private const string Wfs = "http://www.opengis.net/wfs/2.0";
    private const string Fes = "http://www.opengis.net/fes/2.0";
    private const string Gml = "http://www.opengis.net/gml/3.2";
    private const string XLink = "http://www.w3.org/1999/xlink";
    private const string Instance = "http://www.w3.org/2001/XMLSchema-instance";
    private const string Ows = OwsExceptionReport.Namespace;

    private static readonly string[] _implemented = ["KVPEncoding", "ImplementsResultPaging"];

    /// <summary>Table 13 of 09-025r2, and ImplementsSimpleWFS, which is no part of it. All of them shall be there.</summary>
    private static readonly string[] _service =
    [
        "ImplementsBasicWFS",
        "ImplementsTransactionalWFS",
        "ImplementsLockingWFS",
        "KVPEncoding",
        "XMLEncoding",
        "SOAPEncoding",
        "ImplementsInheritance",
        "ImplementsRemoteResolve",
        "ImplementsResultPaging",
        "ImplementsStandardJoins",
        "ImplementsSpatialJoins",
        "ImplementsTemporalJoins",
        "ImplementsFeatureVersioning",
        "ManageStoredQueries",
        "ImplementsSimpleWFS",
    ];

    /// <summary>Table 5 of 09-026r2. All 15 names shall be there.</summary>
    private static readonly string[] _filter =
    [
        "ImplementsQuery",
        "ImplementsAdHocQuery",
        "ImplementsFunctions",
        "ImplementsResourceId",
        "ImplementsMinStandardFilter",
        "ImplementsStandardFilter",
        "ImplementsMinSpatialFilter",
        "ImplementsSpatialFilter",
        "ImplementsMinTemporalFilter",
        "ImplementsTemporalFilter",
        "ImplementsVersionNav",
        "ImplementsSorting",
        "ImplementsExtendedOperators",
        "ImplementsMinimumXPath",
        "ImplementsSchemaElementFunc",
    ];

    private static readonly string[] _filterImplemented =
    [
        "ImplementsQuery",
        "ImplementsMinStandardFilter",
        "ImplementsMinSpatialFilter",
    ];

    private static readonly string[] _comparisons =
    [
        "PropertyIsEqualTo",
        "PropertyIsNotEqualTo",
        "PropertyIsLessThan",
        "PropertyIsGreaterThan",
        "PropertyIsLessThanOrEqualTo",
        "PropertyIsGreaterThanOrEqualTo",
        "PropertyIsLike",
        "PropertyIsNull",
        "PropertyIsBetween",
    ];

    /// <summary>The start of the document, up to the list of types. It holds every address, so it is written per request.</summary>
    public static byte[] Head(Capabilities capabilities, string address) =>
        Write(capabilities, address, toTheEnd: false).Bytes;

    /// <summary>
    /// The rest, from the list of types on, with every type. It holds no address, so all requests share it. The places
    /// in it: the start of the list, the start of each type, the end of the last type, and the end of the list.
    /// </summary>
    public static (ReadOnlyMemory<byte> Bytes, int[] Places) Rest(Capabilities capabilities)
    {
        var (bytes, cut, places) = Write(capabilities, "", toTheEnd: true);
        return (bytes.AsMemory(cut), [.. places.Select(place => place - cut)]);
    }

    private static (byte[] Bytes, int Cut, int[] Places) Write(Capabilities capabilities, string address, bool toTheEnd)
    {
        using var buffer = new MemoryStream();
        var cut = 0;
        int[] places = [];
        using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            xml.WriteStartDocument();
            xml.WriteStartElement("wfs", "WFS_Capabilities", Wfs);
            xml.WriteAttributeString("version", "2.0.0");
            foreach (var (prefix, uri) in new[] { ("ows", Ows), ("fes", Fes), ("gml", Gml), ("xlink", XLink) })
            {
                xml.WriteAttributeString("xmlns", prefix, null, uri);
            }
            xml.WriteAttributeString(
                "xsi",
                "schemaLocation",
                Instance,
                $"{Wfs} http://schemas.opengis.net/wfs/2.0/wfs.xsd"
            );

            WriteIdentification(xml, capabilities);
            WriteOperations(xml, capabilities, $"{address}/wfs?");

            xml.Flush();
            cut = (int)buffer.Length;
            if (!toTheEnd)
            {
                return (buffer.ToArray(), cut, places);
            }

            places = WriteTypes(xml, buffer, capabilities);
            WriteFilter(xml);
            xml.WriteEndElement();
        }
        return (buffer.ToArray(), cut, places);
    }

    private static void WriteIdentification(XmlWriter xml, Capabilities capabilities)
    {
        xml.WriteStartElement("ows", "ServiceIdentification", Ows);
        Text(xml, "ows", Ows, "Title", capabilities.Title);
        Text(xml, "ows", Ows, "ServiceType", "WFS");
        Text(xml, "ows", Ows, "ServiceTypeVersion", WfsVersions.Served);
        xml.WriteEndElement();
    }

    private static void WriteOperations(XmlWriter xml, Capabilities capabilities, string href)
    {
        var count = capabilities.CountDefault.ToString(CultureInfo.InvariantCulture);
        xml.WriteStartElement("ows", "OperationsMetadata", Ows);
        Operation(xml, "GetCapabilities", href, () =>
        {
            Domain(xml, "Parameter", "AcceptVersions", WfsVersions.Served);
            Domain(xml, "Parameter", "AcceptFormats", "text/xml");
        });
        Operation(xml, "DescribeFeatureType", href, () => Domain(xml, "Parameter", "outputFormat", OutputFormats.Gml));
        Operation(xml, "GetFeature", href, () =>
        {
            Domain(xml, "Parameter", "resultType", "results", "hits");
            Domain(xml, "Parameter", "outputFormat", OutputFormats.Gml, OutputFormats.GeoJson, OutputFormats.Json);
            Domain(xml, "Parameter", "resolve", "none");
            Constraint(xml, "ows", Ows, "CountDefault", count);
        });
        // GDAL reads ImplementsResultPaging only here, and CountDefault inside GetFeature; QGIS reads this one.
        Constraint(xml, "ows", Ows, "CountDefault", count);
        foreach (var name in _service)
        {
            Constraint(xml, "ows", Ows, name, _implemented.Contains(name) ? "TRUE" : "FALSE");
        }
        xml.WriteEndElement();
    }

    private static void Operation(XmlWriter xml, string name, string href, Action content)
    {
        xml.WriteStartElement("ows", "Operation", Ows);
        xml.WriteAttributeString("name", name);
        xml.WriteStartElement("ows", "DCP", Ows);
        xml.WriteStartElement("ows", "HTTP", Ows);
        xml.WriteStartElement("ows", "Get", Ows);
        xml.WriteAttributeString("xlink", "href", XLink, RequestText.ForXml(href));
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
        content();
        xml.WriteEndElement();
    }

    /// <summary>A parameter with the values that work.</summary>
    private static void Domain(XmlWriter xml, string element, string name, params string[] values)
    {
        xml.WriteStartElement("ows", element, Ows);
        xml.WriteAttributeString("name", name);
        xml.WriteStartElement("ows", "AllowedValues", Ows);
        foreach (var value in values)
        {
            Text(xml, "ows", Ows, "Value", value);
        }
        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    /// <summary>A value that is fixed, as in the tables of both standards.</summary>
    private static void Constraint(XmlWriter xml, string prefix, string ns, string name, string value)
    {
        xml.WriteStartElement(prefix, "Constraint", ns);
        xml.WriteAttributeString("name", name);
        xml.WriteStartElement("ows", "NoValues", Ows);
        xml.WriteEndElement();
        Text(xml, "ows", Ows, "DefaultValue", value);
        xml.WriteEndElement();
    }

    private static int[] WriteTypes(XmlWriter xml, MemoryStream buffer, Capabilities capabilities)
    {
        xml.Flush();
        var start = (int)buffer.Length;
        if (capabilities.Types.IsEmpty)
        {
            return [start, start, start]; // wfs.xsd wants one type or more, so an empty list would not be valid
        }
        xml.WriteStartElement("wfs", "FeatureTypeList", Wfs);
        // The list has no attribute, and its start tag ends where the first type begins.
        List<int> places = [start, start + "<wfs:FeatureTypeList>".Length];
        foreach (var type in capabilities.Types)
        {
            var definition = type.Definition;
            xml.WriteStartElement("wfs", "FeatureType", Wfs);
            // The only attribute: GDAL takes the last one for the namespace.
            xml.WriteAttributeString("xmlns", FeatureTypes.Prefix, null, RequestText.ForXml(capabilities.Namespace));
            Text(xml, "wfs", Wfs, "Name", FeatureTypes.QualifiedName(type));
            Text(
                xml,
                "wfs",
                Wfs,
                "Title",
                string.IsNullOrWhiteSpace(definition.Title) ? definition.Name : definition.Title
            );
            if (definition.Abstract.Length > 0)
            {
                Text(xml, "wfs", Wfs, "Abstract", definition.Abstract);
            }
            // Only the form as a URN: QGIS takes the form from here and swaps the axes by the definition.
            var offered = CrsNames.Offered(type);
            Text(xml, "wfs", Wfs, "DefaultCRS", CrsNames.Urn(offered[0]));
            foreach (var other in offered[1..])
            {
                Text(xml, "wfs", Wfs, "OtherCRS", CrsNames.Urn(other));
            }
            if (type.Geographic is { } box)
            {
                xml.WriteStartElement("ows", "WGS84BoundingBox", Ows);
                Text(xml, "ows", Ows, "LowerCorner", $"{Number(box.MinX)} {Number(box.MinY)}");
                Text(xml, "ows", Ows, "UpperCorner", $"{Number(box.MaxX)} {Number(box.MaxY)}");
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.Flush();
            places.Add((int)buffer.Length);
        }
        xml.WriteEndElement();
        xml.Flush();
        places.Add((int)buffer.Length);
        return [.. places];
    }

    private static void WriteFilter(XmlWriter xml)
    {
        xml.WriteStartElement("fes", "Filter_Capabilities", Fes);
        xml.WriteStartElement("fes", "Conformance", Fes);
        foreach (var name in _filter)
        {
            Constraint(xml, "fes", Fes, name, _filterImplemented.Contains(name) ? "TRUE" : "FALSE");
        }
        xml.WriteEndElement();

        xml.WriteStartElement("fes", "Scalar_Capabilities", Fes);
        xml.WriteStartElement("fes", "LogicalOperators", Fes);
        xml.WriteEndElement();
        xml.WriteStartElement("fes", "ComparisonOperators", Fes);
        foreach (var name in _comparisons)
        {
            Named(xml, "ComparisonOperator", name);
        }
        xml.WriteEndElement();
        xml.WriteEndElement();

        xml.WriteStartElement("fes", "Spatial_Capabilities", Fes);
        xml.WriteStartElement("fes", "GeometryOperands", Fes);
        Named(xml, "GeometryOperand", "gml:Envelope"); // a QName, so the prefix is declared at the root
        xml.WriteEndElement();
        xml.WriteStartElement("fes", "SpatialOperators", Fes);
        Named(xml, "SpatialOperator", "BBOX");
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    private static void Named(XmlWriter xml, string element, string name)
    {
        xml.WriteStartElement("fes", element, Fes);
        xml.WriteAttributeString("name", name);
        xml.WriteEndElement();
    }

    private static void Text(XmlWriter xml, string prefix, string ns, string element, string value) =>
        xml.WriteElementString(prefix, element, ns, RequestText.ForXml(value));

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
