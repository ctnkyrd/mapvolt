using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// GDAL reads a gml:CurvePropertyType as COMPOUNDCURVE unless a comment directly after the element narrows it, as
/// GDAL writes it itself: <c>&lt;!-- restricted to LineString --&gt;</c>. Curves of PostGIS are sent straight, so a
/// line column only ever holds LineStrings. GDAL knows no such comment for points or for any geometry.
/// </summary>
public sealed class SchemaRestrictionTests
{
    private const string Gml = "http://www.opengis.net/gml/3.2";
    private const string GmlAddress = "http://schemas.opengis.net/gml/3.2.1/gml.xsd";
    private static readonly XNamespace _xsd = "http://www.w3.org/2001/XMLSchema";

    /// <summary>
    /// The declared PostGIS type, what the inspector makes of it (TableInfo: OnlyKind, and multi unless single), the
    /// GML 3.2 type, and the comment GDAL 3.14 writes for the geometry it reads back (ogr2ogr -dsco FORMAT=GML3.2).
    /// </summary>
    public static TheoryData<string, GeometryKind?, bool, string, string?> Types =>
        new()
        {
            { "POINT", GeometryKind.Point, false, "Point", null },
            { "MULTIPOINT", GeometryKind.Point, true, "MultiPoint", null },
            { "LINESTRING", GeometryKind.Line, false, "Curve", "LineString" },
            { "CIRCULARSTRING", GeometryKind.Line, false, "Curve", "LineString" },
            { "COMPOUNDCURVE", GeometryKind.Line, false, "Curve", "LineString" },
            { "MULTILINESTRING", GeometryKind.Line, true, "MultiCurve", "MultiLineString" },
            { "MULTICURVE", GeometryKind.Line, true, "MultiCurve", "MultiLineString" },
            { "POLYGON", GeometryKind.Polygon, false, "Surface", "Polygon" },
            { "CURVEPOLYGON", GeometryKind.Polygon, false, "Surface", "Polygon" },
            { "MULTIPOLYGON", GeometryKind.Polygon, true, "MultiSurface", "MultiPolygon" },
            { "MULTISURFACE", GeometryKind.Polygon, true, "MultiSurface", "MultiPolygon" },
            { "GEOMETRY", null, true, "Geometry", null },
            { "GEOMETRYCOLLECTION", null, true, "Geometry", null },
        };

    [Theory]
    [MemberData(nameof(Types))]
    public async Task Each_type_has_exactly_its_comment_directly_after_the_geometry(
        string postgis,
        GeometryKind? kind,
        bool multi,
        string gml,
        string? restricted
    )
    {
        await using var server = TestServer.Start();
        var layer = Layer("ways").Table([new("name", AttributeType.Text)], kind, multi);

        var text = await server.GetSchemaAsync(snapshot: Snapshot(null, layer));

        var geometry = XDocument
            .Parse(text)
            .Descendants(_xsd + "element")
            .Single(element => element.Attribute("name")?.Value == "geom");
        Assert.Equal($"gml:{gml}PropertyType", geometry.Attribute("type")?.Value);
        var element = $"<xsd:element name=\"geom\" type=\"gml:{gml}PropertyType\" minOccurs=\"0\"/>";
        var expected = restricted is null ? $"{element}\n" : $"{element} <!-- restricted to {restricted} -->\n";
        Assert.True(text.Contains(expected, StringComparison.Ordinal), $"{postgis}: no line {expected}in\n{text}");
        Assert.Equal(restricted is null ? 0 : 1, Count(text, "restricted to"));
        Assert.Equal(restricted is null ? 0 : 1, Count(text, "<!--"));
        Validate(text);
    }

    /// <summary>The comment belongs to its own layer: GDAL takes any matching comment after the element.</summary>
    [Fact]
    public async Task Each_layer_of_a_document_has_its_own_comment()
    {
        await using var server = TestServer.Start();
        var snapshot = Snapshot(
            null,
            Layer("ways").Table([], GeometryKind.Line),
            Layer("places").Table([new("name", AttributeType.Text)], GeometryKind.Point),
            Layer("areas").Table([], GeometryKind.Polygon, multi: true)
        );

        var document = XDocument.Parse(await server.GetSchemaAsync(snapshot: snapshot));

        var comments = document
            .Descendants(_xsd + "complexType")
            .ToDictionary(
                type => type.Attribute("name")!.Value,
                type => string.Join("|", type.DescendantNodes().OfType<XComment>().Select(comment => comment.Value))
            );
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["waysType"] = " restricted to LineString ",
                ["placesType"] = "",
                ["areasType"] = " restricted to MultiPolygon ",
            },
            comments
        );
    }

    [Fact]
    public void The_stored_schemas_are_valid()
    {
        foreach (var name in new[] { "geometries", "parcels", "properties", "values", "names", "empty" })
        {
            Validate(Page.Stored($"{name}.xsd", "schemas"));
        }
    }

    private static int Count(string text, string part)
    {
        var (count, at) = (0, 0);
        while ((at = text.IndexOf(part, at, StringComparison.Ordinal)) >= 0)
        {
            (count, at) = (count + 1, at + part.Length);
        }
        return count;
    }

    /// <summary>Compiles the schema. The OGC files are not in the repository, so GML is a small stand-in.</summary>
    private static void Validate(string schema)
    {
        var errors = new List<string>();
        var set = new XmlSchemaSet { XmlResolver = new GmlOnly() };
        set.ValidationEventHandler += (_, e) => errors.Add($"{e.Severity}: {e.Message}");
        using var reader = XmlReader.Create(
            new StringReader(schema),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }
        );
        set.Add(null, reader);
        set.Compile();
        Assert.Empty(errors);
    }

    private sealed class GmlOnly : XmlResolver
    {
        private const string StandIn = $"""
            <xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:gml="{Gml}" targetNamespace="{Gml}" elementFormDefault="qualified">
            <xsd:complexType name="AbstractFeatureType" abstract="true"><xsd:sequence/></xsd:complexType>
            <xsd:element name="AbstractFeature" type="gml:AbstractFeatureType" abstract="true"/>
            <xsd:complexType name="PointPropertyType"><xsd:sequence><xsd:any processContents="skip" minOccurs="0"/></xsd:sequence></xsd:complexType>
            <xsd:complexType name="CurvePropertyType"><xsd:sequence><xsd:any processContents="skip" minOccurs="0"/></xsd:sequence></xsd:complexType>
            <xsd:complexType name="SurfacePropertyType"><xsd:sequence><xsd:any processContents="skip" minOccurs="0"/></xsd:sequence></xsd:complexType>
            <xsd:complexType name="MultiPointPropertyType"><xsd:sequence><xsd:any processContents="skip" minOccurs="0"/></xsd:sequence></xsd:complexType>
            <xsd:complexType name="MultiCurvePropertyType"><xsd:sequence><xsd:any processContents="skip" minOccurs="0"/></xsd:sequence></xsd:complexType>
            <xsd:complexType name="MultiSurfacePropertyType"><xsd:sequence><xsd:any processContents="skip" minOccurs="0"/></xsd:sequence></xsd:complexType>
            <xsd:complexType name="GeometryPropertyType"><xsd:sequence><xsd:any processContents="skip" minOccurs="0"/></xsd:sequence></xsd:complexType>
            </xsd:schema>
            """;

        public override object GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn) =>
            absoluteUri.AbsoluteUri == GmlAddress
                ? new MemoryStream(Encoding.UTF8.GetBytes(StandIn))
                : throw new XmlException($"No network in tests: {absoluteUri}");
    }
}
