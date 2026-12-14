using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// The Capabilities against the rules of OGC 06-042, 7.2.4 and the element order of capabilities_1_3_0.xsd.
/// </summary>
public sealed class CapabilitiesTests
{
    private static readonly XNamespace _wms = "http://www.opengis.net/wms";
    private static readonly XNamespace _xlink = "http://www.w3.org/1999/xlink";
    private static readonly XNamespace _xsi = "http://www.w3.org/2001/XMLSchema-instance";

    // Sequence of the children as in the schema; elements that Mapvolt never writes are left out.
    private static readonly Dictionary<string, string[]> _order = new()
    {
        ["WMS_Capabilities"] = ["Service", "Capability"],
        ["Service"] = ["Name", "Title", "OnlineResource", "LayerLimit", "MaxWidth", "MaxHeight"],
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
            "CRS",
            "EX_GeographicBoundingBox",
            "BoundingBox",
            "Style",
            "MinScaleDenominator",
            "MaxScaleDenominator",
            "Layer",
        ],
        ["EX_GeographicBoundingBox"] =
        [
            "westBoundLongitude",
            "eastBoundLongitude",
            "southBoundLatitude",
            "northBoundLatitude",
        ],
        ["Style"] = ["Name", "Title"],
    };

    private static void CheckOrder(XElement element)
    {
        Assert.Equal(_wms, element.Name.Namespace);
        var allowed = _order.GetValueOrDefault(element.Name.LocalName, []);
        var places = element.Elements().Select(child => Array.IndexOf(allowed, child.Name.LocalName)).ToArray();
        Assert.DoesNotContain(-1, places);
        Assert.Equal(places.Order(), places);
        foreach (var child in element.Elements())
        {
            CheckOrder(child);
        }
    }

    private static IEnumerable<XElement> NamedLayers(XDocument document) =>
        document.Descendants(_wms + "Layer").Where(layer => layer.Element(_wms + "Name") is not null);

    private static XElement LayerOf(XDocument document, string name) =>
        NamedLayers(document).Single(layer => layer.Element(_wms + "Name")!.Value == name);

    private static double[] Geographic(XElement layer) =>
        [
            .. layer
                .Element(_wms + "EX_GeographicBoundingBox")!
                .Elements()
                .Select(e => double.Parse(e.Value, CultureInfo.InvariantCulture)),
        ];

    private static double[] BoundingBox(XElement layer, string crs)
    {
        var box = layer.Elements(_wms + "BoundingBox").Single(b => b.Attribute("CRS")!.Value == crs);
        return
        [
            .. new[] { "minx", "miny", "maxx", "maxy" }.Select(name =>
                double.Parse(box.Attribute(name)!.Value, CultureInfo.InvariantCulture)
            ),
        ];
    }

    private static void Near(double[] expected, double[] actual, double tolerance)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], actual[i], tolerance);
        }
    }

    private static XDocument Write(Snapshot snapshot) =>
        XDocument.Load(new MemoryStream(new Capabilities(snapshot, 4096).Write("http://example.org", WmsVersion.V130)));

    [Fact]
    public async Task The_document_has_the_parts_of_the_standard_in_order()
    {
        await using var server = TestServer.Start(pictureSide: 3456);
        var address = server.Address.ToString(); // with a slash at the end

        var document = await server.GetCapabilitiesAsync();

        var root = document.Root!;
        Assert.Equal(_wms + "WMS_Capabilities", root.Name);
        Assert.Equal("1.3.0", root.Attribute("version")!.Value);
        Assert.Equal(
            "http://www.opengis.net/wms http://schemas.opengis.net/wms/1.3.0/capabilities_1_3_0.xsd",
            root.Attribute(_xsi + "schemaLocation")!.Value
        );
        CheckOrder(root);

        var service = root.Element(_wms + "Service")!;
        Assert.Equal("WMS", service.Element(_wms + "Name")!.Value);
        Assert.Equal("City maps", service.Element(_wms + "Title")!.Value);
        Assert.Equal("50", service.Element(_wms + "LayerLimit")!.Value);
        Assert.Equal("3456", service.Element(_wms + "MaxWidth")!.Value);
        Assert.Equal("3456", service.Element(_wms + "MaxHeight")!.Value);
        Assert.Equal(address, service.Element(_wms + "OnlineResource")!.Attribute(_xlink + "href")!.Value);

        var capability = root.Element(_wms + "Capability")!;
        foreach (var (operation, format) in new[] { ("GetCapabilities", "text/xml"), ("GetMap", "image/png") })
        {
            var element = capability.Element(_wms + "Request")!.Element(_wms + operation)!;
            Assert.Equal(format, element.Element(_wms + "Format")!.Value);
            Assert.Equal(
                $"{address}wms?",
                element.Descendants(_wms + "OnlineResource").Single().Attribute(_xlink + "href")!.Value
            );
        }
        Assert.Equal("XML", capability.Element(_wms + "Exception")!.Value);
        Assert.Null(capability.Element(_wms + "Layer")!.Element(_wms + "Name"));
    }

    [Fact]
    public async Task Every_wms_layer_is_listed_by_name_with_crs_boxes_and_styles()
    {
        await using var server = TestServer.Start();

        var document = await server.GetCapabilitiesAsync();

        Assert.Equal(
            ["parcels", "roads", "stops"],
            NamedLayers(document).Select(layer => layer.Element(_wms + "Name")!.Value)
        );
        foreach (var layer in document.Descendants(_wms + "Layer"))
        {
            Assert.Equal("0", layer.Attribute("queryable")!.Value);
            Assert.Equal("EPSG:3857", layer.Element(_wms + "CRS")!.Value);
            Assert.Single(layer.Elements(_wms + "EX_GeographicBoundingBox"));
            Assert.Single(layer.Elements(_wms + "BoundingBox"));
        }
        Assert.Equal(
            ["thin", "default"],
            LayerOf(document, "roads").Elements(_wms + "Style").Select(style => style.Element(_wms + "Name")!.Value)
        );
    }

    [Fact]
    public async Task Extents_match_postgis()
    {
        await using var server = TestServer.Start();

        var document = await server.GetCapabilitiesAsync();

        // ST_Transform of both boxes in PostGIS 3.7.0 with PROJ 9.9.0. Order here: west, east, south, north.
        Near([26, 45, 36, 42], Geographic(LayerOf(document, "roads")), 0);
        Near(
            [2894306.760625113, 4300621.372044271, 5009377.085697311, 5160979.444049781],
            BoundingBox(LayerOf(document, "roads"), "EPSG:3857"),
            1e-6
        );
        Near(
            [28.746089091824686, 29.64440437594421, 39.5447121794509, 41.25481646431225],
            Geographic(LayerOf(document, "parcels")),
            1e-12
        );
        Near([3200000, 4800000, 3300000, 5050000], BoundingBox(LayerOf(document, "parcels"), "EPSG:3857"), 0);
        // The root is the box around all of them.
        Near([26, 45, 36, 42], Geographic(document.Descendants(_wms + "Layer").First()), 0);
    }

    [Fact]
    public void A_north_first_crs_writes_its_box_north_first()
    {
        var document = Write(
            Samples.WithCrs(Samples.Snapshot(), FakeProjection.Mercator, FakeProjection.Tm30, FakeProjection.Wgs84)
        );

        var layer = LayerOf(document, "roads");
        Assert.Equal(["EPSG:3857", "EPSG:5254", "EPSG:4326"], layer.Elements(_wms + "CRS").Select(crs => crs.Value));
        Near([4_000_000, 250_000, 4_600_000, 750_000], BoundingBox(layer, "EPSG:5254"), 0);
        Near([36, 26, 42, 45], BoundingBox(layer, "EPSG:4326"), 0); // OGC 06-042, 6.7.4, example 2
        Near([26, 45, 36, 42], Geographic(layer), 0); // always longitude and latitude by name
    }

    [Fact]
    public void A_single_point_gets_a_box_with_an_area()
    {
        var document = Write(
            Samples.Snapshot(
                null,
                Samples.Layer("metres", FakeProjection.Mercator, new Box(100, 200, 100, 200), "default"),
                Samples.Layer("degrees", FakeProjection.Wgs84, new Box(30, 40, 30, 41), "default"),
                Samples.Layer("corner", FakeProjection.Wgs84, new Box(180, 90, 180, 90), "default")
            )
        );

        Near([99.5, 199.5, 100.5, 200.5], BoundingBox(LayerOf(document, "metres"), "EPSG:3857"), 1e-9);
        Near([29.99995, 30.00005, 40, 41], Geographic(LayerOf(document, "degrees")), 1e-9);
        var corner = Geographic(LayerOf(document, "corner"));
        Assert.True(corner[0] < 180 && corner[1] == 180 && corner[2] < 90 && corner[3] == 90);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(16384)]
    public void The_box_of_a_single_point_can_be_drawn_at_the_largest_picture_side(int side)
    {
        Crs[] published = [FakeProjection.Mercator, FakeProjection.Wgs84];
        const double Edge = 20037508.342789244;
        var snapshot = Samples.WithCrs(
            Samples.Snapshot(
                null,
                Samples.Layer(
                    "metres",
                    FakeProjection.Mercator,
                    new Box(3200000, 4800000, 3200000, 4800000),
                    "default"
                ),
                Samples.Layer("degrees", FakeProjection.Wgs84, new Box(32.85, 39.92, 32.85, 39.92), "default"),
                Samples.Layer("corner", FakeProjection.Mercator, new Box(Edge, Edge, Edge, Edge), "default"),
                // PostGIS keeps estimated extents with 32 bits: one point near the origin is not quite a point.
                Samples.Layer("almost", FakeProjection.Mercator, new Box(1, 1, 1.0000001, 1.0000001), "default")
            ),
            published
        );
        var document = XDocument.Load(
            new MemoryStream(new Capabilities(snapshot, side).Write("http://example.org", WmsVersion.V130))
        );

        var boxes = NamedLayers(document)
            .SelectMany(layer => layer.Elements(_wms + "BoundingBox"), (layer, box) => (layer, box))
            .ToArray();
        Assert.Equal(8, boxes.Length);
        foreach (var (layer, box) in boxes)
        {
            // Exactly the text of the document, as a client would copy it.
            var parameters = WmsParameters.Read(
                $"VERSION=1.3.0&LAYERS={layer.Element(_wms + "Name")!.Value}&CRS={box.Attribute("CRS")!.Value}"
                    + $"&BBOX={box.Attribute("minx")!.Value},{box.Attribute("miny")!.Value},"
                    + $"{box.Attribute("maxx")!.Value},{box.Attribute("maxy")!.Value}"
                    + $"&WIDTH={side}&HEIGHT={side}&FORMAT=image/png"
            );

            var map = new GetMapReader().Read(parameters, snapshot, side);

            Assert.Equal(new PixelSize(side, side), map.View.Size);
        }
    }

    [Fact]
    public async Task Without_layers_the_document_is_still_complete()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Samples.Snapshot() with
        {
            InOrder = [],
            Layers = System.Collections.Frozen.FrozenDictionary<string, CompiledLayer>.Empty,
        };

        var document = await server.GetCapabilitiesAsync();

        CheckOrder(document.Root!);
        Assert.Empty(NamedLayers(document));
        Assert.Single(document.Descendants(_wms + "Layer"));
        Assert.Single(document.Descendants(_wms + "EX_GeographicBoundingBox"));
    }

    public static TheoryData<string, (double, double)[][], string?, string?> Scales =>
        new()
        {
            {
                "no limits",
                [
                    [(0, double.PositiveInfinity)],
                ],
                null,
                null
            },
            {
                "one rule",
                [
                    [(0, 25000)],
                ],
                null,
                "25000"
            },
            {
                "both ends",
                [
                    [(1000, 50000)],
                ],
                "1000",
                "50000"
            },
            {
                "around two rules",
                [
                    [(0, 10000), (5000, 50000)],
                ],
                null,
                "50000"
            },
            {
                "one rule without a limit",
                [
                    [(0, 10000), (0, double.PositiveInfinity)],
                ],
                null,
                null
            },
            {
                "around all styles",
                [
                    [(500, 10000)],
                    [(2000, 70000.5)],
                ],
                "500",
                "70000.5"
            },
            {
                "a style without limits",
                [
                    [(500, 10000)],
                    [(0, double.PositiveInfinity)],
                ],
                null,
                null
            },
            {
                "no rules",
                [
                    [],
                ],
                null,
                null
            },
        };

    [Theory]
    [MemberData(nameof(Scales))]
    public void Scale_limits_are_written_only_if_they_hold_for_every_rule(
        string name,
        (double, double)[][] styles,
        string? min,
        string? max
    )
    {
        var layer = Samples.Layer("scaled", FakeProjection.Mercator, null) with
        {
            Styles = [.. styles.Select((ranges, i) => Samples.Style($"s{i}", ranges))],
        };

        var written = LayerOf(Write(Samples.Snapshot(null, layer)), "scaled");

        Assert.True(min == written.Element(_wms + "MinScaleDenominator")?.Value, name);
        Assert.True(max == written.Element(_wms + "MaxScaleDenominator")?.Value, name);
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
                Definition = layer.Definition with { Title = Title, Abstract = "Satır 1\nSatır 2 \u0001 son" },
            }
        );

        var document = await server.GetCapabilitiesAsync();

        Assert.Equal(Title, document.Descendants(_wms + "Service").Single().Element(_wms + "Title")!.Value);
        Assert.Equal(Title, LayerOf(document, "parcels").Element(_wms + "Title")!.Value);
        Assert.Equal("Satır 1\nSatır 2 ? son", LayerOf(document, "parcels").Element(_wms + "Abstract")!.Value);
    }

    /// <summary>
    /// OGC 06-042, 6.2.4 and OGC 01-068r3, 6.1.4. The old names are those of 01-068r3, 7.1.3.1 and 7.1.3.3.
    /// </summary>
    [Theory]
    [InlineData("REQUEST=GetCapabilities", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.3.0", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.3", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.3.1", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.10.0", "1.3.0")] // as text it is below 1.3.0
    [InlineData("REQUEST=GetCapabilities&VERSION=2.0.0", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=99999999999999999999.0.0", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.99999999999999999999.0", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.2.99", "1.1.1")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.2.0", "1.1.1")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.1.1", "1.1.1")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.1.0", "1.1.1")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.1", "1.1.1")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.0.0", "1.1.1")]
    [InlineData("REQUEST=GetCapabilities&VERSION=0.0.1", "1.1.1")]
    [InlineData("REQUEST=GetCapabilities&VERSION=abc", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1..1", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.1.1.", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.1.1.1", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=-1.1.1", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=%201.1.1", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&WMTVER=1.1.1", "1.1.1")]
    [InlineData("request=capabilities&wmtver=1.0.0&EXCEPTIONS=BLANK", "1.1.1")]
    [InlineData("REQUEST=capabilities", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&WMTVER=1.0.0&VERSION=1.3.0", "1.3.0")]
    [InlineData("REQUEST=GetCapabilities&WMTVER=1.3.0&VERSION=1.1.1", "1.1.1")]
    [InlineData("REQUEST=GetCapabilities&WMTVER=1.1.1&VERSION=", "1.1.1")]
    public async Task The_version_is_negotiated(string query, string version)
    {
        await using var server = TestServer.Start();

        var document = await server.GetCapabilitiesAsync(
            query,
            version == "1.3.0" ? "text/xml" : "application/vnd.ogc.wms_xml"
        );

        // The label is the version that is written, never the one that was asked for.
        Assert.Equal(version, document.Root!.Attribute("version")!.Value);
        Assert.Equal(version == "1.3.0" ? _wms + "WMS_Capabilities" : "WMT_MS_Capabilities", document.Root.Name);
    }

    [Theory]
    [InlineData("VERSION=1.3.0", "text/xml")]
    [InlineData("VERSION=1.3.0&FORMAT=application/vnd.ogc.wms_xml", "text/xml")] // 06-042, 7.2.3.1
    [InlineData("VERSION=1.3.0&FORMAT=text/html&UPDATESEQUENCE=17", "text/xml")]
    [InlineData("VERSION=1.1.1", "application/vnd.ogc.wms_xml")] // 01-068r3, 6.5.3, table 3
    [InlineData("VERSION=1.1.1&FORMAT=text/html", "application/vnd.ogc.wms_xml")]
    [InlineData("VERSION=1.1.1&FORMAT=Text/XML", "text/xml")]
    public async Task The_content_type_belongs_to_the_version(string query, string contentType)
    {
        await using var server = TestServer.Start();

        await server.GetCapabilitiesAsync("REQUEST=GetCapabilities&" + query, contentType);
    }

    [Theory]
    [InlineData("WMTVER=1.1.1")]
    [InlineData("WMTVER=1.1.1&VERSION=")]
    public async Task A_map_does_not_negotiate(string version)
    {
        await using var server = TestServer.Start();

        var (code, text) = await server.GetErrorAsync(Samples.Map111.Replace("VERSION=1.1.1", version));

        Assert.Equal("MissingParameterValue", code);
        Assert.Contains("VERSION", text);
        Assert.Null(server.Renderer.Last);
    }

    [Fact]
    public async Task A_new_snapshot_gives_a_new_document()
    {
        await using var server = TestServer.Start();
        await server.GetCapabilitiesAsync();

        server.Snapshots.Current = Samples.Snapshot(Samples.Server("New title"));
        var document = await server.GetCapabilitiesAsync();

        Assert.Equal("New title", document.Descendants(_wms + "Title").First().Value);
    }

    [Fact]
    public void The_document_is_built_once_per_snapshot()
    {
        var built = 0;
        var cache = new CapabilitiesCache(snapshot =>
        {
            built++;
            return new Capabilities(snapshot, 4096);
        });
        var snapshot = Samples.Snapshot();

        cache.Get(snapshot, "http://a", WmsVersion.V130);
        cache.Get(snapshot, "http://b", WmsVersion.V130);
        cache.Get(snapshot, "http://a", WmsVersion.V111);
        Assert.Equal(1, built);

        cache.Get(Samples.Snapshot(), "http://a", WmsVersion.V130);
        Assert.Equal(2, built);
    }

    [Fact]
    public void Invented_addresses_do_not_fill_the_memory()
    {
        var cache = new CapabilitiesCache(snapshot => new Capabilities(snapshot, 4096));
        var snapshot = Samples.Snapshot();
        for (var i = 0; i < 1000; i++)
        {
            var document = XDocument.Load(new MemoryStream(cache.Get(snapshot, $"http://host{i}", WmsVersion.V130)));
            Assert.Equal(
                $"http://host{i}/wms?",
                document.Descendants(_wms + "OnlineResource").Last().Attribute(_xlink + "href")!.Value
            );
        }

        Assert.Equal(CapabilitiesCache.DocumentLimit, cache.Count);
        Assert.Same(
            cache.Get(snapshot, "http://host0", WmsVersion.V130),
            cache.Get(snapshot, "http://host0", WmsVersion.V130)
        );
    }

    [Fact]
    public void Each_version_has_its_own_document_in_the_cache()
    {
        var cache = new CapabilitiesCache(snapshot => new Capabilities(snapshot, 4096));
        var snapshot = Samples.Snapshot();
        for (var round = 0; round < 2; round++)
        {
            foreach (var (version, label) in new[] { (WmsVersion.V111, "1.1.1"), (WmsVersion.V130, "1.3.0") })
            {
                var document = XDocument.Load(new MemoryStream(cache.Get(snapshot, "http://a", version)));
                Assert.Equal(label, document.Root!.Attribute("version")!.Value);
            }
        }
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void Layers_follow_the_order_of_the_document()
    {
        var names = Enumerable.Range(0, 50).Select(i => $"layer{i:00}").ToImmutableArray();
        var snapshot = Samples.Snapshot(
            null,
            [.. names.Reverse().Select(name => Samples.Layer(name, FakeProjection.Mercator, null, "default"))]
        );

        Assert.Equal(
            names.Reverse(),
            NamedLayers(Write(snapshot)).Select(layer => layer.Element(_wms + "Name")!.Value)
        );
    }
}
