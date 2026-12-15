using System.Xml.Linq;
using static Mapvolt.Protocols.Wfs.Tests.SchemaRules;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Everything but the list of layers. <see cref="SchemaRules"/> checks order, prefixes and attributes of each document
/// that these tests read.
/// </summary>
public sealed class CapabilitiesTests
{
    /// <summary>OGC 09-025r2, table 13: all of them shall be there, each with TRUE or FALSE.</summary>
    private static readonly string[] _ofTheStandard =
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
    ];

    private static string? Default(XElement parent, XName constraint, string name) =>
        parent
            .Elements(constraint)
            .SingleOrDefault(element => element.Attribute("name")!.Value == name)
            ?.Element(OwsNs + "DefaultValue")
            ?.Value;

    private static XElement Operation(XElement root, string name) =>
        root.Element(OwsNs + "OperationsMetadata")!
            .Elements(OwsNs + "Operation")
            .Single(operation => operation.Attribute("name")!.Value == name);

    [Fact]
    public async Task The_document_has_all_parts_of_the_standard()
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync();

        Assert.Equal(WfsNs + "WFS_Capabilities", root.Name);
        Assert.Equal("2.0.0", root.Attribute("version")!.Value);
        Assert.Equal(
            [
                OwsNs + "ServiceIdentification",
                OwsNs + "OperationsMetadata",
                WfsNs + "FeatureTypeList",
                FesNs + "Filter_Capabilities",
            ],
            root.Elements().Select(element => element.Name)
        );
        // Pairs of a namespace and the place of its schema.
        var places = root.Attribute(XsiNs + "schemaLocation")!
            .Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var pair = Array.IndexOf(places, WfsNs.NamespaceName);
        Assert.Equal(0, pair % 2);
        Assert.Equal("http://schemas.opengis.net/wfs/2.0/wfs.xsd", places[pair + 1]);
    }

    [Fact]
    public async Task The_service_is_named()
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync();

        var service = root.Element(OwsNs + "ServiceIdentification")!;
        Assert.Equal("City maps", service.Element(OwsNs + "Title")?.Value);
        Assert.Equal("WFS", service.Element(OwsNs + "ServiceType")!.Value);
        Assert.Equal(["2.0.0"], service.Elements(OwsNs + "ServiceTypeVersion").Select(version => version.Value));
    }

    [Theory]
    [InlineData("https://maps.example.org/gis")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://[2001:db8::1]:8080/gis")]
    [InlineData("https://maps.example.org/a&b/\"c\"/<d>/İ")]
    public async Task Three_operations_have_one_address_for_get_and_none_for_post(string address)
    {
        await using var server = TestServer.Start();
        server.PublicAddress = (_, _) => address;

        var root = await server.GetCapabilitiesAsync();

        // Not Transaction: with it QGIS offers to edit the layer.
        var operations = root.Element(OwsNs + "OperationsMetadata")!.Elements(OwsNs + "Operation").ToArray();
        Assert.Equal(
            ["GetCapabilities", "DescribeFeatureType", "GetFeature"],
            operations.Select(operation => operation.Attribute("name")!.Value)
        );
        foreach (var operation in operations)
        {
            var method = Assert.Single(operation.Element(OwsNs + "DCP")!.Element(OwsNs + "HTTP")!.Elements());
            Assert.Equal(OwsNs + "Get", method.Name);
            Assert.Equal($"{address}/wfs?", method.Attribute(XlinkNs + "href")!.Value);
        }
        Assert.Empty(root.Descendants(OwsNs + "Post"));
    }

    /// <summary>
    /// Names of OGC 09-025r2, table 12, and resultType. Sections is ignored and the CRSs stand at each type, so both
    /// names are missing on purpose.
    /// </summary>
    [Fact]
    public async Task Each_operation_names_the_values_that_work()
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync();

        // 2.0.2 is accepted and answered as 2.0.0. Whether it is listed is left open.
        Assert.Equal(["2.0.0"], Values("GetCapabilities", "AcceptVersions").Except(["2.0.2"]));
        Assert.Equal(["text/xml"], Values("GetCapabilities", "AcceptFormats"));
        Assert.Contains("application/gml+xml; version=3.2", Values("DescribeFeatureType", "outputFormat"));
        // ArcGIS for JavaScript 4.20 to 4.27 knows only application/json. GDAL would pick json, so it is not announced.
        Assert.Equal(
            ["application/gml+xml; version=3.2", "application/geo+json", "application/json"],
            Values("GetFeature", "outputFormat")
        );
        Assert.Equal(["results", "hits"], Values("GetFeature", "resultType"));
        Assert.Equal(["none"], Values("GetFeature", "resolve"));
        Assert.DoesNotContain(root.Descendants(OwsNs + "Parameter"), parameter =>
            parameter.Attribute("name")!.Value is "Sections" or "srsName"
        );

        IEnumerable<string> Values(string operation, string name) =>
            Operation(root, operation)
                .Elements(OwsNs + "Parameter")
                .Single(parameter => parameter.Attribute("name")!.Value == name)
                .Element(OwsNs + "AllowedValues")!
                .Elements(OwsNs + "Value")
                .Select(value => value.Value);
    }

    /// <summary>
    /// GDAL reads it only inside GetFeature, QGIS in both places. Without it they choose their own size of a page.
    /// </summary>
    [Theory]
    [InlineData(10_000, "10000")]
    [InlineData(2_500, "2500")]
    [InlineData(1_000_000, "1000000")]
    public async Task The_page_size_is_announced_for_GetFeature_and_globally(int configured, string expected)
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync(
            Samples.Full() with
            {
                Server = Samples.Server(pageFeatures: configured),
            }
        );

        Assert.Equal(expected, Default(Operation(root, "GetFeature"), OwsNs + "Constraint", "CountDefault"));
        Assert.Equal(
            expected,
            Default(root.Element(OwsNs + "OperationsMetadata")!, OwsNs + "Constraint", "CountDefault")
        );
    }

    /// <summary>GDAL reads ImplementsResultPaging only directly below OperationsMetadata, not inside an operation.</summary>
    [Fact]
    public async Task The_service_says_what_it_can_and_what_it_cannot()
    {
        await using var server = TestServer.Start();

        var operations = (await server.GetCapabilitiesAsync()).Element(OwsNs + "OperationsMetadata")!;

        // ImplementsSimpleWFS is not in table 13. A server may add names of its own (8.3.5.1).
        foreach (var name in _ofTheStandard.Append("ImplementsSimpleWFS"))
        {
            var expected = name is "KVPEncoding" or "ImplementsResultPaging" ? "TRUE" : "FALSE";
            Assert.Equal((name, expected), (name, Default(operations, OwsNs + "Constraint", name)));
        }
    }

    /// <summary>OGC 09-026r2, 7.14.2: all 15 names of table 5 shall be there, each with TRUE or FALSE.</summary>
    [Fact]
    public async Task The_filter_part_says_what_is_true()
    {
        await using var server = TestServer.Start();

        var filter = (await server.GetCapabilitiesAsync()).Element(FesNs + "Filter_Capabilities")!;

        string[] works = ["ImplementsQuery", "ImplementsMinStandardFilter", "ImplementsMinSpatialFilter"];
        string[] missing =
        [
            "ImplementsAdHocQuery", // wants sorting
            "ImplementsFunctions",
            "ImplementsResourceId",
            "ImplementsStandardFilter", // wants PropertyIsNil
            "ImplementsSpatialFilter",
            "ImplementsMinTemporalFilter",
            "ImplementsTemporalFilter",
            "ImplementsVersionNav",
            "ImplementsSorting",
            "ImplementsExtendedOperators",
            "ImplementsMinimumXPath",
            "ImplementsSchemaElementFunc",
        ];
        var conformance = filter.Element(FesNs + "Conformance")!;
        Assert.Equal(15, conformance.Elements().Count());
        Assert.All(works, name => Assert.Equal("TRUE", Default(conformance, FesNs + "Constraint", name)));
        Assert.All(missing, name => Assert.Equal("FALSE", Default(conformance, FesNs + "Constraint", name)));
    }

    /// <summary>GDAL filters on its side if one of the first seven names is missing.</summary>
    [Fact]
    public async Task The_filter_part_lists_exactly_the_operators_that_work()
    {
        await using var server = TestServer.Start();

        var filter = (await server.GetCapabilitiesAsync()).Element(FesNs + "Filter_Capabilities")!;

        Assert.Single(filter.Descendants(FesNs + "LogicalOperators"));
        string[] comparisons =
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
        Assert.Equal(comparisons.Order(StringComparer.Ordinal), Names("ComparisonOperator"));
        Assert.Equal(["BBOX"], Names("SpatialOperator"));

        // The name is a QName, so its prefix must be declared.
        var operand = Assert.Single(
            filter.Descendants(FesNs + "GeometryOperand").DistinctBy(e => e.Attribute("name")!.Value)
        );
        Assert.Equal("gml:Envelope", operand.Attribute("name")!.Value);
        Assert.Equal("http://www.opengis.net/gml/3.2", operand.GetNamespaceOfPrefix("gml")?.NamespaceName);

        foreach (
            var absent in new[] { "Id_Capabilities", "Temporal_Capabilities", "Functions", "Extended_Capabilities" }
        )
        {
            Assert.Null(filter.Element(FesNs + absent));
        }

        IEnumerable<string> Names(string element) =>
            filter.Descendants(FesNs + element).Select(e => e.Attribute("name")!.Value).Order(StringComparer.Ordinal);
    }
}
