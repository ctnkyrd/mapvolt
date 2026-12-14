using System.Globalization;
using System.Xml.Linq;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// The Capabilities of WMS 1.1.1 against the rules of OGC 01-068r3, 7.1.4, and the element order of its DTD
/// (annex A.1). The elements have no namespace.
/// </summary>
public sealed class Capabilities111Tests
{
    private const string Query = "VERSION=1.1.1&REQUEST=GetCapabilities";
    private const string ContentType = "application/vnd.ogc.wms_xml";

    private static readonly XNamespace _xlink = "http://www.w3.org/1999/xlink";

    // Content model of the DTD; optional elements that Mapvolt never writes are left out.
    private static readonly Dictionary<string, string[]> _order = new()
    {
        ["WMT_MS_Capabilities"] = ["Service", "Capability"],
        ["Service"] = ["Name", "Title", "OnlineResource"],
        ["Capability"] = ["Request", "Exception", "Layer"],
        ["Request"] = ["GetCapabilities", "GetMap"],
        ["GetCapabilities"] = ["Format", "DCPType"],
        ["GetMap"] = ["Format", "DCPType"],
        ["DCPType"] = ["HTTP"],
        ["HTTP"] = ["Get"],
        ["Get"] = ["OnlineResource"],
        ["Exception"] = ["Format"],
        ["Layer"] =
        [
            "Name",
            "Title",
            "Abstract",
            "SRS",
            "LatLonBoundingBox",
            "BoundingBox",
            "Style",
            "ScaleHint",
            "Layer",
        ],
        ["Style"] = ["Name", "Title"],
    };

    // Attributes that the DTD knows and Mapvolt writes. Any other makes the document invalid.
    private static readonly Dictionary<string, string[]> _attributes = new()
    {
        ["WMT_MS_Capabilities"] = ["version"],
        ["OnlineResource"] = ["xlink", "type", "href"],
        ["Layer"] = ["queryable"],
        ["LatLonBoundingBox"] = ["minx", "miny", "maxx", "maxy"],
        ["BoundingBox"] = ["SRS", "minx", "miny", "maxx", "maxy"],
        ["ScaleHint"] = ["min", "max"],
    };

    private static void CheckForm(XElement element)
    {
        var name = element.Name.LocalName;
        Assert.Equal(XNamespace.None, element.Name.Namespace);
        Assert.Equal(_attributes.GetValueOrDefault(name, []), element.Attributes().Select(a => a.Name.LocalName));
        var allowed = _order.GetValueOrDefault(name, []);
        var places = element.Elements().Select(child => Array.IndexOf(allowed, child.Name.LocalName)).ToArray();
        Assert.DoesNotContain(-1, places);
        Assert.Equal(places.Order(), places);
        foreach (var child in element.Elements())
        {
            CheckForm(child);
        }
    }

    private static Task<XDocument> WriteAsync(Snapshot snapshot) => TestServer.DocumentOfAsync(snapshot, "1.1.1");

    private static XElement LayerOf(XDocument document, string name) =>
        document.Descendants("Layer").Single(layer => layer.Element("Name")?.Value == name);

    /// <summary>minx, miny, maxx, maxy.</summary>
    private static double[] Sides(XElement box) =>
        [.. new[] { "minx", "miny", "maxx", "maxy" }.Select(name => Number(box, name))];

    private static double Number(XElement element, string attribute) =>
        double.Parse(element.Attribute(attribute)!.Value, CultureInfo.InvariantCulture);

    private static double[] BoundingBox(XElement layer, string srs) =>
        Sides(layer.Elements("BoundingBox").Single(box => box.Attribute("SRS")!.Value == srs));

    [Fact]
    public async Task The_document_has_the_parts_of_the_standard_in_order()
    {
        await using var server = TestServer.Start();
        var address = server.Address.ToString(); // with a slash at the end

        var document = await server.GetCapabilitiesAsync(Query, ContentType);

        var type = document.DocumentType!;
        Assert.Equal("WMT_MS_Capabilities", type.Name);
        Assert.Equal("http://schemas.opengis.net/wms/1.1.1/WMS_MS_Capabilities.dtd", type.SystemId);
        Assert.True(string.IsNullOrEmpty(type.PublicId) && string.IsNullOrEmpty(type.InternalSubset));
        var root = document.Root!;
        Assert.Equal("WMT_MS_Capabilities", root.Name);
        Assert.Equal("1.1.1", root.Attribute("version")!.Value);
        CheckForm(root);

        var service = root.Element("Service")!;
        Assert.Equal("OGC:WMS", service.Element("Name")!.Value); // 7.1.4.2
        Assert.Equal("City maps", service.Element("Title")!.Value);
        Assert.Equal(address, service.Element("OnlineResource")!.Attribute(_xlink + "href")!.Value);

        var capability = root.Element("Capability")!;
        var request = capability.Element("Request")!;
        Assert.Equal(
            [ContentType, "text/xml"],
            request.Element("GetCapabilities")!.Elements("Format").Select(format => format.Value)
        );
        Assert.Equal("image/png", Assert.Single(request.Element("GetMap")!.Elements("Format")).Value);
        foreach (var link in request.Descendants("OnlineResource"))
        {
            Assert.Equal($"{address}wms?", link.Attribute(_xlink + "href")!.Value);
        }
        Assert.Equal("application/vnd.ogc.se_xml", capability.Element("Exception")!.Value);
        Assert.Null(capability.Element("Layer")!.Element("Name"));
    }

    [Fact]
    public async Task Both_versions_list_the_same_layers_styles_and_titles()
    {
        await using var server = TestServer.Start();

        var old = await server.GetCapabilitiesAsync(Query, ContentType);
        var current = await server.GetCapabilitiesAsync();

        Assert.Equal(Content(current), Content(old));
        Assert.Equal(
            ["parcels", "roads", "stops"],
            old.Descendants("Layer").Skip(1).Select(l => l.Element("Name")!.Value)
        );

        static string[] Content(XDocument document) =>
            [
                .. document
                    .Descendants()
                    .Where(e =>
                        e.Name.LocalName is "Name" or "Title" or "Abstract" && e.Parent!.Name.LocalName != "Service"
                    )
                    .Select(e => $"{e.Parent!.Name.LocalName}/{e.Name.LocalName}={e.Value}"),
            ];
    }

    [Fact]
    public async Task Every_box_is_east_first_and_only_names_of_epsg_are_listed()
    {
        var crs84 = FakeProjection.Wgs84 with { Id = "CRS:84", NorthFirst = false };
        var snapshot = Samples.WithCrs(
            Samples.Snapshot(),
            FakeProjection.Mercator,
            FakeProjection.Tm30,
            FakeProjection.Wgs84
        );
        snapshot = snapshot with
        {
            PublishedCrs = [.. snapshot.PublishedCrs, crs84],
            InOrder =
            [
                .. snapshot.InOrder.Select(layer =>
                    layer with
                    {
                        Extent = layer.Extent with
                        {
                            Published = [.. layer.Extent.Published, new PublishedBox(crs84, layer.Extent.Geographic)],
                        },
                    }
                ),
            ],
        };

        var document = await WriteAsync(snapshot);

        CheckForm(document.Root!);
        foreach (var layer in document.Descendants("Layer"))
        {
            string[] srs = ["EPSG:3857", "EPSG:5254", "EPSG:4326"];
            Assert.Equal(srs, layer.Elements("SRS").Select(element => element.Value)); // one per element, 7.1.4.5.5
            Assert.Equal(srs, layer.Elements("BoundingBox").Select(box => box.Attribute("SRS")!.Value));
        }
        // The same boxes as in the test for 1.3.0, where these two are north first.
        var roads = LayerOf(document, "roads");
        Assert.Equal([250_000, 4_000_000, 750_000, 4_600_000], BoundingBox(roads, "EPSG:5254"));
        Assert.Equal([26, 36, 45, 42], BoundingBox(roads, "EPSG:4326")); // 6.5.5.1
        Assert.Equal([26, 36, 45, 42], Sides(roads.Element("LatLonBoundingBox")!)); // 7.1.4.5.6
    }

    /// <summary>A client asks for the box it found, in the same version. It must come back as the same box.</summary>
    [Fact]
    public async Task A_map_of_the_box_in_the_document_shows_the_extent_of_the_layer()
    {
        var snapshot = Samples.WithCrs(Samples.Snapshot(), FakeProjection.Tm30, FakeProjection.Wgs84);
        var layer = LayerOf(await WriteAsync(snapshot), "roads");

        foreach (
            var (srs, expected) in new[]
            {
                ("EPSG:5254", new Box(250_000, 4_000_000, 750_000, 4_600_000)),
                ("EPSG:4326", new Box(26, 36, 45, 42)),
            }
        )
        {
            var box = layer.Elements("BoundingBox").Single(b => b.Attribute("SRS")!.Value == srs);
            var parameters = WmsParameters.Read(
                $"VERSION=1.1.1&LAYERS=roads&SRS={srs}&WIDTH=200&HEIGHT=100&FORMAT=image/png"
                    + $"&BBOX={box.Attribute("minx")!.Value},{box.Attribute("miny")!.Value},"
                    + $"{box.Attribute("maxx")!.Value},{box.Attribute("maxy")!.Value}"
            );

            Assert.Equal(expected, new GetMapReader().Read(parameters, snapshot, 4096).View.Box);
        }
    }

    /// <summary>
    /// 7.1.4.5.8: the diagonal of a pixel in metres. Expected values by hand: denominator x 0.00028 x 1.41421356.
    /// </summary>
    [Theory]
    [InlineData(0, 25000, 0, 9.8994949)]
    [InlineData(1000, 50000, 0.39597980, 19.7989899)]
    public async Task The_scale_hint_is_the_diagonal_of_a_pixel(double from, double to, double min, double max)
    {
        var document = await WriteAsync(Samples.Snapshot(null, Scaled(from, to)));

        CheckForm(document.Root!);
        var hint = LayerOf(document, "scaled").Element("ScaleHint")!;
        Assert.Equal(min, Number(hint, "min"), 1e-7);
        Assert.Equal(max, Number(hint, "max"), 1e-7);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task Without_an_upper_limit_there_is_no_scale_hint(double from)
    {
        var document = await WriteAsync(Samples.Snapshot(null, Scaled(from, double.PositiveInfinity)));

        Assert.Empty(document.Descendants("ScaleHint"));
    }

    private static CompiledLayer Scaled(double from, double to) =>
        Samples.Layer("scaled", FakeProjection.Mercator, null) with
        {
            Styles = [Samples.Style("default", (from, to))],
        };

    [Fact]
    public async Task Without_layers_the_document_is_still_complete()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Samples.Snapshot() with
        {
            InOrder = [],
            Layers = System.Collections.Frozen.FrozenDictionary<string, CompiledLayer>.Empty,
        };

        var document = await server.GetCapabilitiesAsync(Query, ContentType);

        CheckForm(document.Root!);
        var layer = Assert.Single(document.Descendants("Layer"));
        Assert.Equal("EPSG:3857", layer.Element("SRS")!.Value);
        Assert.NotNull(layer.Element("LatLonBoundingBox"));
    }

    [Fact]
    public async Task Texts_are_escaped_and_turkish_letters_survive()
    {
        await using var server = TestServer.Start();
        const string Title = "İstanbul <şehir> & \"çöğüş\" ılık ]]>";
        var layer = Samples.Layer("parcels", FakeProjection.Mercator, null, "default");
        server.Snapshots.Current = Samples.Snapshot(
            Samples.Server(Title),
            layer with
            {
                Definition = layer.Definition with { Title = Title, Abstract = "Satır 1 \u0001 son" },
            }
        );

        var document = await server.GetCapabilitiesAsync(Query, ContentType);

        Assert.Equal(Title, document.Root!.Element("Service")!.Element("Title")!.Value);
        Assert.Equal(Title, LayerOf(document, "parcels").Element("Title")!.Value);
        Assert.Equal("Satır 1 ? son", LayerOf(document, "parcels").Element("Abstract")!.Value);
    }
}
