using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// The content models of wfs.xsd 2.0, filterCapabilities.xsd 2.0 and the files of OWS Common 1.1.0, written by hand for
/// the elements that Mapvolt may use. An element that is not listed here holds only text. The schema files are not in
/// this repository; the client tests validate against them.
/// </summary>
internal static class SchemaRules
{
    public static readonly XNamespace WfsNs = "http://www.opengis.net/wfs/2.0";
    public static readonly XNamespace OwsNs = "http://www.opengis.net/ows/1.1";
    public static readonly XNamespace FesNs = "http://www.opengis.net/fes/2.0";
    public static readonly XNamespace XlinkNs = "http://www.w3.org/1999/xlink";
    public static readonly XNamespace XsiNs = "http://www.w3.org/2001/XMLSchema-instance";

    private static readonly Dictionary<XNamespace, string> _prefixes = new()
    {
        [WfsNs] = "wfs",
        [OwsNs] = "ows",
        [FesNs] = "fes",
        [XlinkNs] = "xlink",
        [XsiNs] = "xsi",
    };

    private const string Domain =
        "(ows:AllowedValues |ows:AnyValue |ows:NoValues |ows:ValuesReference )(ows:DefaultValue )?(ows:Meaning )?"
        + "(ows:DataType )?(ows:UOM |ows:ReferenceSystem )?(ows:Metadata )*";

    /// <summary>The children in their order, as a regular expression. Each name ends with a space.</summary>
    private static readonly Dictionary<string, string> _children = new()
    {
        ["ows:ExceptionReport"] = "(ows:Exception )+",
        ["ows:Exception"] = "(ows:ExceptionText )*",
        ["wfs:WFS_Capabilities"] =
            "(ows:ServiceIdentification )?(ows:OperationsMetadata )?(wfs:FeatureTypeList )?"
            + "(fes:Filter_Capabilities )?",
        ["ows:ServiceIdentification"] =
            "(ows:Title )*(ows:Abstract )*(ows:Keywords )*ows:ServiceType (ows:ServiceTypeVersion )+(ows:Profile )*"
            + "(ows:Fees )?(ows:AccessConstraints )*",
        ["ows:OperationsMetadata"] =
            "(ows:Operation ){2,}(ows:Parameter )*(ows:Constraint )*(ows:ExtendedCapabilities )?",
        ["ows:Operation"] = "(ows:DCP )+(ows:Parameter )*(ows:Constraint )*(ows:Metadata )*",
        ["ows:DCP"] = "ows:HTTP ",
        ["ows:HTTP"] = "(ows:Get |ows:Post )+",
        ["ows:Get"] = "(ows:Constraint )*",
        ["ows:Parameter"] = Domain,
        ["ows:Constraint"] = Domain,
        ["fes:Constraint"] = Domain,
        ["ows:AllowedValues"] = "(ows:Value |ows:Range )+",
        ["wfs:FeatureTypeList"] = "(wfs:FeatureType )+",
        ["wfs:FeatureType"] =
            "wfs:Name (wfs:Title )*(wfs:Abstract )*(ows:Keywords )*wfs:DefaultCRS (wfs:OtherCRS )*(wfs:OutputFormats )?"
            + "(ows:WGS84BoundingBox )*(wfs:MetadataURL )*(wfs:ExtendedDescription )?",
        ["ows:WGS84BoundingBox"] = "ows:LowerCorner ows:UpperCorner ",
        ["fes:Filter_Capabilities"] =
            "fes:Conformance (fes:Id_Capabilities )?(fes:Scalar_Capabilities )?(fes:Spatial_Capabilities )?"
            + "(fes:Temporal_Capabilities )?(fes:Functions )?(fes:Extended_Capabilities )?",
        ["fes:Conformance"] = "(fes:Constraint )+",
        ["fes:Scalar_Capabilities"] = "(fes:LogicalOperators )?(fes:ComparisonOperators )?",
        ["fes:ComparisonOperators"] = "(fes:ComparisonOperator )+",
        ["fes:Spatial_Capabilities"] = "fes:GeometryOperands fes:SpatialOperators ",
        ["fes:GeometryOperands"] = "(fes:GeometryOperand )+",
        ["fes:SpatialOperators"] = "(fes:SpatialOperator )+",
        ["fes:SpatialOperator"] = "(fes:GeometryOperands )?",
    };

    /// <summary>The attributes in the order of the alphabet, as a regular expression. All others have none.</summary>
    private static readonly Dictionary<string, string> _attributes = new()
    {
        ["ows:ExceptionReport"] = "version (xsi:schemaLocation )?",
        ["ows:Exception"] = "exceptionCode (locator )?",
        ["wfs:WFS_Capabilities"] = "version (xsi:schemaLocation )?",
        ["ows:Operation"] = "name ",
        ["ows:Parameter"] = "name ",
        ["ows:Constraint"] = "name ",
        ["fes:Constraint"] = "name ",
        ["ows:Get"] = "xlink:href (xlink:type )?",
        ["ows:WGS84BoundingBox"] = "(crs )?(dimensions )?",
        ["fes:ComparisonOperator"] = "name ",
        ["fes:SpatialOperator"] = "name ",
        ["fes:GeometryOperand"] = "name ",
    };

    /// <summary>Reads the text as XML without a DTD and checks prefixes, order of elements and attributes.</summary>
    public static XElement Check(string xml)
    {
        CheckPrefixes(xml);
        var root = XDocument.Parse(xml).Root!;
        foreach (var element in root.DescendantsAndSelf())
        {
            var name = NameOf(element.Name);
            var children = string.Concat(element.Elements().Select(child => NameOf(child.Name) + " "));
            Assert.Matches($"^{name}: {_children.GetValueOrDefault(name, "")}$", $"{name}: {children}");
            var attributes = element
                .Attributes()
                .Where(a => !a.IsNamespaceDeclaration)
                .Select(a => NameOf(a.Name) + " ")
                .Order(StringComparer.Ordinal);
            Assert.Matches(
                $"^{name}: {_attributes.GetValueOrDefault(name, "")}$",
                $"{name}: {string.Concat(attributes)}"
            );
        }
        return root;
    }

    /// <summary>Some clients search the text for a name with its prefix, so the prefixes are part of the contract.</summary>
    private static void CheckPrefixes(string xml)
    {
        using var reader = XmlReader.Create(
            new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }
        );
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }
            Assert.Equal(NameOf(XName.Get(reader.LocalName, reader.NamespaceURI)), reader.Name);
            while (reader.MoveToNextAttribute())
            {
                if (reader.Prefix.Length > 0 && reader.Prefix != "xmlns")
                {
                    Assert.Equal(NameOf(XName.Get(reader.LocalName, reader.NamespaceURI)), reader.Name);
                }
            }
        }
    }

    private static string NameOf(XName name) =>
        name.Namespace == XNamespace.None ? name.LocalName
        : _prefixes.TryGetValue(name.Namespace, out var prefix) ? $"{prefix}:{name.LocalName}"
        : name.ToString();

    /// <summary>The start tags of an element as they stand in the text, without its name.</summary>
    public static string[] StartTags(string xml, string name) =>
        [.. Regex.Matches(xml, $"<{name}((?: [^>]*)?)>").Select(match => match.Groups[1].Value.Trim())];
}
