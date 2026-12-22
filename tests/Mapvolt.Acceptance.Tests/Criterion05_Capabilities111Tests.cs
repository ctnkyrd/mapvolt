using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Criterion 5 and section 13, "WMS versions": the Capabilities of WMS 1.1.1 (OGC 01-068r3). The document has no
/// namespace, and its DTD is strict about the order of the elements. The DTD itself is not in this repository: the
/// rules below are the part of it that a map server without GetFeatureInfo can need.
/// </summary>
[Trait("Criterion", "5")]
public sealed class Criterion05_Capabilities111Tests(TestDatabase database, Criterion05_Capabilities111Tests.City city)
    : IClassFixture<Criterion05_Capabilities111Tests.City>
{
    private const string Title = "Şehir \"haritası\" <İ & ı>";
    private const string DtdAddress = "http://schemas.opengis.net/wms/1.1.1/WMS_MS_Capabilities.dtd";

    /// <summary>The names are in no alphabetical order. The extents are that of the home box (see seed.sql).</summary>
    private static readonly string Layers = """
          two_squares:
            title: 'Pusula <ğ> & "Yön"'
            abstract: Two squares
            source: city
            table: mapvolt_acceptance.compass
            extent: [3600000, 4800000, 3600256, 4800256]
            styles:
              default: { rules: [ { fill: "#d02010" } ] }
              night: { rules: [ { fill: "#000040" } ] }
          near:
            source: city
            table: mapvolt_acceptance.compass
            extent: [3600000, 4800000, 3600256, 4800256]
            styles: { default: { rules: [ { scale: { to: 10000 }, fill: "#d02010" }, { scale: { from: 5000, to: 25000 }, fill: "#000040" } ] } }
          middle:
            source: city
            table: mapvolt_acceptance.compass
            extent: [3600000, 4800000, 3600256, 4800256]
            styles: { default: { rules: [ { scale: { from: 1000, to: 25000 }, fill: "#d02010" } ] } }
          far:
            source: city
            table: mapvolt_acceptance.compass
            extent: [3600000, 4800000, 3600256, 4800256]
            styles: { default: { rules: [ { scale: { from: 1000 }, fill: "#d02010" } ] } }
          a_style_without_limit:
            source: city
            table: mapvolt_acceptance.compass
            extent: [3600000, 4800000, 3600256, 4800256]
            styles:
              default: { rules: [ { scale: { to: 25000 }, fill: "#d02010" } ] }
              night: { rules: [ { fill: "#000040" } ] }
          features_only:
            source: city
            table: mapvolt_acceptance.compass
            services: [wfs]
        """;

    public sealed class City()
        : SharedServer(Documents.WithLayers(Layers, "server: { title: 'Şehir \"haritası\" <İ & ı>' }"));

    /// <summary>The children of each element in their order: ? at most one, * any number, + at least one.</summary>
    private static readonly Dictionary<string, string> Children = new(StringComparer.Ordinal)
    {
        ["WMT_MS_Capabilities"] = "Service Capability",
        ["Service"] = "Name Title Abstract? KeywordList? OnlineResource ContactInformation? Fees? AccessConstraints?",
        ["KeywordList"] = "Keyword*",
        ["Capability"] = "Request Exception Layer?",
        ["Request"] = "GetCapabilities GetMap",
        ["GetCapabilities"] = "Format+ DCPType+",
        ["GetMap"] = "Format+ DCPType+",
        ["DCPType"] = "HTTP",
        ["HTTP"] = "Get",
        ["Get"] = "OnlineResource",
        ["Exception"] = "Format+",
        ["Layer"] =
            "Name? Title Abstract? KeywordList? SRS* LatLonBoundingBox? BoundingBox* Attribution? Style* ScaleHint? Layer*",
        ["Style"] = "Name Title Abstract?",
    };

    /// <summary>The attributes of each element: ? may be missing. An element that is not here has none.</summary>
    private static readonly Dictionary<string, string> Attributes = new(StringComparer.Ordinal)
    {
        ["WMT_MS_Capabilities"] = "version updateSequence?",
        ["Layer"] = "queryable? cascaded? opaque? noSubsets? fixedWidth? fixedHeight?",
        ["LatLonBoundingBox"] = "minx miny maxx maxy",
        ["BoundingBox"] = "SRS minx miny maxx maxy resx? resy?",
        ["ScaleHint"] = "min max",
        ["OnlineResource"] = "type? href",
    };

    [Fact]
    public async Task The_head_names_the_DTD_of_OGC_and_the_root_has_no_namespace()
    {
        var document = await ReadAsync();

        Assert.Equal("WMT_MS_Capabilities", document.DocumentType?.Name);
        Assert.Equal(DtdAddress, document.DocumentType?.SystemId);
        Assert.Equal("1.1.1", (string?)document.Root!.Attribute("version"));
        Assert.All(document.Descendants(), element => Assert.Equal(XNamespace.None, element.Name.Namespace));
    }

    /// <summary>The DTD wants the declaration on each link. On any other element, also on the root, it is an error.</summary>
    [Fact]
    public async Task Xlink_is_declared_on_each_OnlineResource_and_nowhere_else()
    {
        var all = (await ReadAsync()).Descendants().ToArray();

        var links = all.Where(element => element.Name.LocalName == "OnlineResource").ToArray();
        Assert.True(links.Length >= 3, "The service, GetCapabilities and GetMap each need an address.");
        Assert.All(links, link =>
        {
            Assert.Equal(Wms.Link.NamespaceName, (string?)link.Attribute(XNamespace.Xmlns + "xlink"));
            Assert.NotEqual("", (string?)link.Attribute(Wms.Link + "href") ?? "");
            Assert.True((string?)link.Attribute(Wms.Link + "type") is null or "simple");
        });
        Assert.DoesNotContain(all.Except(links).Attributes(), attribute =>
            attribute.IsNamespaceDeclaration || attribute.Name.Namespace != XNamespace.None
        );
    }

    [Fact]
    public async Task Elements_and_attributes_are_those_of_the_DTD_in_its_order()
    {
        foreach (var element in (await ReadAsync()).Descendants())
        {
            var name = element.Name.LocalName;
            AssertFits(name, "children", element.Elements().Select(child => child.Name.LocalName), Children);
            var attributes = element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration);
            // The order of attributes has no meaning, so they are put into the order of the rule.
            var order = Attributes.GetValueOrDefault(name, "").Replace("?", "", StringComparison.Ordinal).Split(' ');
            AssertFits(
                name,
                "attributes",
                attributes
                    .Select(attribute => attribute.Name.LocalName)
                    .OrderBy(attribute => Array.IndexOf(order, attribute)),
                Attributes
            );
        }
    }

    [Fact]
    public async Task The_service_has_its_title_and_no_size_limits()
    {
        var document = await ReadAsync();
        var service = document.Root!.Element("Service")!;

        Assert.Equal("OGC:WMS", service.Element("Name")?.Value);
        Assert.Equal(Title, service.Element("Title")?.Value);
        Assert.DoesNotContain(document.Descendants(), element =>
            element.Name.LocalName is "LayerLimit" or "MaxWidth" or "MaxHeight"
        );
    }

    [Fact]
    public async Task Formats_are_those_of_version_1_1_1()
    {
        var capability = (await ReadAsync()).Root!.Element("Capability")!;
        var request = capability.Element("Request")!;

        Assert.Contains("application/vnd.ogc.wms_xml", Formats(request.Element("GetCapabilities")!));
        Assert.Equal(["image/png"], Formats(request.Element("GetMap")!));
        Assert.Contains("application/vnd.ogc.se_xml", Formats(capability.Element("Exception")!));
    }

    [Fact]
    public async Task Layers_have_the_order_the_texts_and_the_styles_of_the_document()
    {
        var layers = Named(await ReadAsync());

        Assert.Equal(
            ["two_squares", "near", "middle", "far", "a_style_without_limit"],
            layers.Select(layer => layer.Element("Name")!.Value)
        );
        Assert.Equal("Pusula <ğ> & \"Yön\"", layers[0].Element("Title")?.Value);
        Assert.Equal("Two squares", layers[0].Element("Abstract")?.Value);
        Assert.Equal(
            ["default", "night"],
            layers[0].Elements("Style").Select(style => style.Element("Name")!.Value).Order(StringComparer.Ordinal)
        );
        Assert.All(layers, layer => Assert.True((string?)layer.Attribute("queryable") is null or "0"));
    }

    /// <summary>SRS is inherited from outer layers. CRS:84 is not a name of 1.1.1.</summary>
    [Fact]
    public async Task EPSG_3857_and_EPSG_4326_are_announced_as_SRS_and_CRS_84_is_not()
    {
        string[] systems = ["EPSG:3857", "EPSG:4326"];
        var document = await ReadAsync();

        Assert.All(Named(document), layer =>
        {
            Assert.Equal(systems, Outwards(layer).Elements("SRS").Select(srs => srs.Value).Distinct());
            Assert.Equal(systems, layer.Elements("BoundingBox").Select(box => (string?)box.Attribute("SRS")));
        });
        Assert.DoesNotContain("CRS:84", document.ToString(), StringComparison.Ordinal);
    }

    /// <summary>East is x, also in degrees. West is 32.34 and south 39.5 here, so a swap cannot go unnoticed.</summary>
    [Fact]
    public async Task Every_box_is_east_first()
    {
        var layer = Named(await ReadAsync())[0];
        double[] degrees = [Longitude(3600000), Latitude(4800000), Longitude(3600256), Latitude(4800256)];

        AssertNear([3600000, 4800000, 3600256, 4800256], BoxOf("EPSG:3857"), 1);
        AssertNear(degrees, BoxOf("EPSG:4326"), 1e-5); // OGC 01-068r3, 6.5.5.1
        AssertNear(degrees, Outwards(layer).Elements("LatLonBoundingBox").First(), 1e-4);

        XElement BoxOf(string srs) =>
            Assert.Single(layer.Elements("BoundingBox"), box => (string?)box.Attribute("SRS") == srs);
    }

    /// <summary>
    /// The diagonal of a pixel in metres: denominator x 0.00028 x the square root of 2. 1:25,000 is 9.8995 and 1:1,000
    /// is 0.3960. The layer is visible where any rule of any style is.
    /// </summary>
    [Theory]
    [InlineData("near", 0, 9.8995)]
    [InlineData("middle", 0.3960, 9.8995)]
    public async Task ScaleHint_is_the_diagonal_of_a_pixel(string name, double min, double max)
    {
        var layer = Named(await ReadAsync()).Single(layer => layer.Element("Name")!.Value == name);

        var hint = Assert.Single(layer.Elements("ScaleHint"));

        Assert.Equal(min, (double)hint.Attribute("min")!, 0.001);
        Assert.Equal(max, (double)hint.Attribute("max")!, 0.001);
    }

    /// <summary>The DTD requires "max", and servers disagree about how to write "none". A hint is inherited, too.</summary>
    [Theory]
    [InlineData("two_squares")]
    [InlineData("far")]
    [InlineData("a_style_without_limit")]
    public async Task ScaleHint_is_absent_without_an_upper_limit(string name)
    {
        var layer = Named(await ReadAsync()).Single(layer => layer.Element("Name")!.Value == name);

        Assert.Empty(Outwards(layer).Elements("ScaleHint"));
    }

    /// <summary>What a client does that knows nothing but this document. The address is a prefix that ends in ? or &amp;.</summary>
    [Theory]
    [InlineData("default", "#d02010")]
    [InlineData("night", "#000040")]
    public async Task A_map_asked_for_with_the_values_of_the_document_is_right(string style, string colour)
    {
        var document = await ReadAsync();
        var map = document.Root!.Element("Capability")!.Element("Request")!.Element("GetMap")!;
        var layer = Named(document)[0];
        var box = layer.Elements("BoundingBox").First();
        var address = (string)map.Descendants("OnlineResource").First().Attribute(Wms.Link + "href")!;
        Assert.Matches("[?&]$", address);
        string[] parameters =
        [
            "SERVICE=WMS",
            "REQUEST=" + map.Name.LocalName,
            "VERSION=" + (string?)document.Root!.Attribute("version"),
            "LAYERS=" + layer.Element("Name")!.Value,
            "STYLES=" + layer.Elements("Style").Select(s => s.Element("Name")!.Value).Single(s => s == style),
            "SRS=" + Uri.EscapeDataString((string)box.Attribute("SRS")!),
            "BBOX=" + string.Join(',', Corners.Select(corner => (string?)box.Attribute(corner))),
            "FORMAT=" + Uri.EscapeDataString(map.Element("Format")!.Value),
            "WIDTH=256",
            "HEIGHT=256",
        ];
        var server = await city.GetAsync(database);

        using var answer = await server.Client.GetAsync(
            address + string.Join('&', parameters),
            TestContext.Current.CancellationToken
        );
        var picture = Png.Decode(await Wms.ReadMapAsync(answer));

        Assert.Equal((256, 256), (picture.Width, picture.Height));
        Assert.Equal(Pixel.Of(colour), picture[60, 36]);
        Assert.Equal(Pixel.Of(colour), picture[190, 210]);
        Assert.Equal(Pixel.Of("#ffffff"), picture[128, 128]);
        Assert.Equal(Pixel.Of("#ffffff"), picture[60, 220]); // red here if the map were upside down
    }

    private static readonly string[] Corners = ["minx", "miny", "maxx", "maxy"];

    private async Task<XDocument> ReadAsync()
    {
        var server = await city.GetAsync(database);
        using var answer = await server.Client.GetAsync(
            "/wms?SERVICE=WMS&VERSION=1.1.1&REQUEST=GetCapabilities",
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var document = await Wms.ReadDocumentAsync(answer);
        Assert.Equal("WMT_MS_Capabilities", document.Root!.Name.ToString());
        return document;
    }

    private static void AssertFits(
        string element,
        string what,
        IEnumerable<string> found,
        Dictionary<string, string> rules
    )
    {
        var rule = rules.GetValueOrDefault(element, "");
        var pattern = Regex.Replace(rule, @"(\w+)([?*+]?) ?", "(?:$1 )$2");
        var list = string.Concat(found.Select(name => name + " "));
        Assert.True(Regex.IsMatch(list, $"^{pattern}$"), $"{element} has the {what} '{list}', the rule is '{rule}'.");
    }

    private static void AssertNear(double[] expected, XElement box, double tolerance)
    {
        for (var i = 0; i < Corners.Length; i++)
        {
            Assert.Equal(expected[i], (double)box.Attribute(Corners[i])!, tolerance);
        }
    }

    private static IEnumerable<string> Formats(XElement parent) => parent.Elements("Format").Select(f => f.Value);

    private static XElement[] Named(XDocument document) =>
        [.. document.Descendants("Layer").Where(layer => layer.Element("Name") is not null)];

    /// <summary>The layer itself first, then the layers round it.</summary>
    private static IEnumerable<XElement> Outwards(XElement layer) =>
        layer.AncestorsAndSelf("Layer").OrderByDescending(outer => outer.Ancestors().Count());

    private static double Longitude(double x) => x / 6378137 * 180 / Math.PI;

    private static double Latitude(double y) => Math.Atan(Math.Sinh(y / 6378137)) * 180 / Math.PI;
}
