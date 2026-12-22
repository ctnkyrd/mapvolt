using System.Globalization;
using System.Net;
using System.Xml.Linq;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>Criterion 5: what GetCapabilities says. The order of the elements is that of the schema of WMS 1.3.0.</summary>
[Trait("Criterion", "5")]
public sealed class Criterion05_CapabilitiesTests(TestDatabase database, Criterion05_CapabilitiesTests.City city)
    : IClassFixture<Criterion05_CapabilitiesTests.City>
{
    private const string Title = "Şehir \"haritası\" <İ & ı>";

    private static readonly XNamespace W = Wms.Namespace;

    private static readonly string Layers = """
          compass:
            title: 'Pusula <ğ> & "Yön"'
            abstract: Two squares
            source: city
            table: mapvolt_acceptance.compass
            extent: [3600000, 4800000, 3600256, 4800256]
            styles:
              default: { rules: [ { fill: "#ff0000" } ] }
              night: { rules: [ { fill: "#000040" } ] }
          degrees:
            source: city
            table: mapvolt_acceptance.compass_degrees
          features_only:
            source: city
            table: mapvolt_acceptance.compass
            services: [wfs]
        """;

    public sealed class City()
        : SharedServer(Documents.WithLayers(Layers, "server: { title: 'Şehir \"haritası\" <İ & ı>' }"));

    private const string Xml = "text/xml";
    private const string WmsXml = "application/vnd.ogc.wms_xml";

    /// <summary>
    /// Section 13, "WMS versions", and OGC 06-042, 6.2.4: 1.3.0 for no version and for 1.3.0 or higher, 1.1.1 for
    /// everything below. Versions are numbers. The label is the version that is really written, never the one asked for.
    /// </summary>
    [Theory]
    [InlineData("REQUEST=GetCapabilities", "1.3.0", Xml)] // the path names the service
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities", "1.3.0", Xml)]
    [InlineData("service=wms&request=getcapabilities", "1.3.0", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=", "1.3.0", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0", "1.3.0", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.4.0", "1.3.0", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.10.0", "1.3.0", Xml)] // as text it is below 1.3.0
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=2.0.0", "1.3.0", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=0.9.0", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.0.0", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.1", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.1.0", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.1.1", "1.1.1", WmsXml)]
    [InlineData("service=wms&request=getcapabilities&version=1.1.1", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.2.0", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.2.10", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=banana", "1.3.0", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.1.x", "1.3.0", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&WMTVER=1.0.0", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&WMTVER=1.1.1", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&WMTVER=1.3.0", "1.3.0", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&WMTVER=1.1.1&VERSION=1.3.0", "1.3.0", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.1.1&WMTVER=1.3.0", "1.1.1", WmsXml)]
    [InlineData("REQUEST=capabilities", "1.3.0", Xml)]
    [InlineData("REQUEST=capabilities&VERSION=1.1.1", "1.1.1", WmsXml)]
    [InlineData("REQUEST=capabilities&WMTVER=1.0.0", "1.1.1", WmsXml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.1.1&FORMAT=text/xml", "1.1.1", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.1.1&FORMAT=TEXT%2FXML", "1.1.1", Xml)]
    [InlineData("SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0&FORMAT=text/xml", "1.3.0", Xml)]
    public async Task The_version_is_negotiated(string query, string version, string contentType)
    {
        var server = await city.GetAsync(database);

        using var answer = await server.Client.GetAsync("/wms?" + query, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var root = (await Wms.ReadDocumentAsync(answer)).Root!;
        Assert.Equal(version == "1.3.0" ? W + "WMS_Capabilities" : "WMT_MS_Capabilities", root.Name);
        Assert.Equal(version, (string?)root.Attribute("version"));
        Assert.Equal(contentType, answer.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>Section 13: "accepted here" is GetCapabilities. GetMap needs VERSION, because a guess swaps the axes.</summary>
    [Fact]
    public async Task GetMap_does_not_take_the_old_name_of_the_version()
    {
        var server = await city.GetAsync(database);

        var error = await server.GetErrorAsync(
            MapQuery.Of("compass").AsVersion111().Without("VERSION").With("WMTVER", "1.1.1")
        );

        Assert.Equal("MissingParameterValue", error.Code);
        Assert.Contains("VERSION", error.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_service_has_its_title_and_its_limits()
    {
        var service = (await ReadAsync()).Element(W + "Service")!;

        Assert.Equal("WMS", service.Element(W + "Name")?.Value);
        Assert.Equal(Title, service.Element(W + "Title")?.Value);
        Assert.Equal("50", service.Element(W + "LayerLimit")?.Value);
        var width = int.Parse(service.Element(W + "MaxWidth")!.Value, CultureInfo.InvariantCulture);
        var height = int.Parse(service.Element(W + "MaxHeight")!.Value, CultureInfo.InvariantCulture);
        // Section 8: a multiple of 64, at most 4,096.
        Assert.Equal(width, height);
        Assert.InRange(width, 256, 4096);
        Assert.Equal(0, width % 64);
    }

    [Fact]
    public async Task Every_layer_has_name_title_styles_and_no_feature_info()
    {
        var root = await ReadAsync();

        var layers = Named(root);
        Assert.Equal(["compass", "degrees"], layers.Keys.Order(StringComparer.Ordinal)); // features_only is not WMS
        Assert.Equal("Pusula <ğ> & \"Yön\"", layers["compass"].Element(W + "Title")?.Value);
        Assert.Equal("Two squares", layers["compass"].Element(W + "Abstract")?.Value);
        Assert.Equal("degrees", layers["degrees"].Element(W + "Title")?.Value);
        var styles = layers["compass"].Elements(W + "Style").ToArray();
        Assert.Equal(
            ["default", "night"],
            styles.Select(s => s.Element(W + "Name")!.Value).Order(StringComparer.Ordinal)
        );
        Assert.All(styles, style => Assert.NotEqual("", style.Element(W + "Title")?.Value ?? ""));
        Assert.All(layers.Values, layer =>
            Assert.True((string?)layer.Attribute("queryable") is null or "0" or "false")
        );
    }

    /// <summary>EPSG:3857 comes first, because clients take the first one. CRS is inherited from outer layers.</summary>
    [Fact]
    public async Task Three_systems_are_announced_and_each_has_one_box()
    {
        string[] systems = ["EPSG:3857", "EPSG:4326", "CRS:84"];

        Assert.All(Named(await ReadAsync()).Values, layer =>
        {
            var announced = layer.AncestorsAndSelf(W + "Layer").Elements(W + "CRS").Select(crs => crs.Value);
            Assert.Equal(systems, announced.Distinct());
            Assert.Equal(systems, layer.Elements(W + "BoundingBox").Select(box => (string?)box.Attribute("CRS")));
        });
    }

    /// <summary>
    /// OGC 06-042, 6.7.4: EPSG:4326 is north first, CRS:84 is east first. The corners are from ST_Transform of PostGIS
    /// 3.7.0. The box of the second table is an estimate, see the test below.
    /// </summary>
    [Fact]
    public async Task The_boxes_in_degrees_have_the_axis_order_of_their_system()
    {
        var layers = Named(await ReadAsync());

        foreach (
            var (name, west, south, east, north, outside) in new[]
            {
                ("compass", 32.33935022830277, 39.5447121794509, 32.34164991543012, 39.54648550985632, 1e-5),
                ("degrees", 32.339709554416, 39.544919993952, 32.341326521928, 39.546374678034, 42 / 85_000.0),
            }
        )
        {
            AssertBox(Box(layers[name], "EPSG:4326"), [south, west, north, east], outside, rounding: 1e-6);
            AssertBox(Box(layers[name], "CRS:84"), [west, south, east, north], outside, rounding: 1e-6);
        }
    }

    /// <summary>The box of the document, and the same box in degrees by the formula of the sphere.</summary>
    [Fact]
    public async Task A_layer_with_an_extent_has_both_boxes()
    {
        var layer = Named(await ReadAsync())["compass"];

        AssertBox(Box(layer), [3600000, 4800000, 3600256, 4800256], outside: 1, rounding: 0.01);
        AssertBox(
            Degrees(layer),
            [Longitude(3600000), Latitude(4800000), Longitude(3600256), Latitude(4800256)],
            1e-4,
            1e-6
        );
    }

    /// <summary>The shapes lie in 3600040 4800030 3600220 4800240. An estimate is widened by 5%, so 20% is ample.</summary>
    [Fact]
    public async Task A_layer_in_degrees_has_both_boxes_round_its_shapes()
    {
        var layer = Named(await ReadAsync())["degrees"];

        AssertBox(Box(layer), [3600040, 4800030, 3600220, 4800240], outside: 42, rounding: 0.01);
        AssertBox(
            Degrees(layer),
            [Longitude(3600040), Latitude(4800030), Longitude(3600220), Latitude(4800240)],
            outside: 42 / 85_000.0, // a degree of latitude is about 85,000 units of EPSG:3857 here, one of longitude more
            rounding: 1e-6
        );
    }

    [Fact]
    public async Task Maps_are_offered_as_png_only_and_errors_as_xml()
    {
        var capability = (await ReadAsync()).Element(W + "Capability")!;

        var maps = capability.Element(W + "Request")!.Element(W + "GetMap")!;
        Assert.Equal(["image/png"], maps.Elements(W + "Format").Select(format => format.Value));
        Assert.Equal(
            ["XML"],
            capability.Element(W + "Exception")!.Elements(W + "Format").Select(format => format.Value)
        );
        Assert.Null(capability.Element(W + "Request")!.Element(W + "GetFeatureInfo")); // not before v0.2
    }

    /// <summary>A client that checks the schema, such as deegree or GDAL in strict mode, refuses another order.</summary>
    [Fact]
    public async Task Elements_stand_in_the_order_of_the_schema()
    {
        var root = await ReadAsync();

        AssertOrder(root, "Service", "Capability");
        AssertOrder(
            root.Element(W + "Service")!,
            "Name Title Abstract KeywordList OnlineResource ContactInformation Fees AccessConstraints LayerLimit MaxWidth MaxHeight".Split(
                ' '
            )
        );
        AssertOrder(root.Element(W + "Capability")!, "Request", "Exception", "Layer");
        AssertOrder(root.Element(W + "Capability")!.Element(W + "Request")!, "GetCapabilities", "GetMap");
        foreach (var layer in root.Descendants(W + "Layer"))
        {
            AssertOrder(
                layer,
                (
                    "Name Title Abstract KeywordList CRS EX_GeographicBoundingBox BoundingBox Dimension Attribution AuthorityURL "
                    + "Identifier MetadataURL DataURL FeatureListURL Style MinScaleDenominator MaxScaleDenominator Layer"
                ).Split(' ')
            );
            Assert.NotNull(layer.Element(W + "Title"));
        }
        Assert.NotNull(root.Element(W + "Service")!.Element(W + "OnlineResource"));
    }

    /// <summary>Section 1.2: the order of the document. These names are sorted by no rule, and there are ten of them.</summary>
    [Fact]
    public async Task Layers_stand_in_the_order_of_the_document()
    {
        _ = database.ConnectionString;
        string[] names = ["water", "Parks", "roads", "a_border", "Zoo", "stops", "b2", "names", "B1", "houses"];
        await using var server = await TestServer.StartAsync(
            Documents.WithLayers(
                string.Join(
                    '\n',
                    names.Select(name => $"  {name}: {{ source: city, table: mapvolt_acceptance.compass }}")
                )
            )
        );

        var text = await server.Client.GetStringAsync(
            "/wms?SERVICE=WMS&REQUEST=GetCapabilities",
            TestContext.Current.CancellationToken
        );

        var listed = XDocument.Parse(text).Descendants(W + "Layer").Elements(W + "Name").Select(name => name.Value);
        Assert.Equal(names, listed);
    }

    // ---- addresses: public_url, then a trusted proxy, then the request ----

    private const string TrustMe = "trusted_proxies: [127.0.0.0/8]";
    private const string TrustOthers = "trusted_proxies: [10.0.0.0/8]";
    private const string PublicUrl = "public_url: https://maps.example.org/gis";

    [Theory]
    [InlineData(PublicUrl, false, "https://maps.example.org/gis/wms")]
    [InlineData(PublicUrl + ", " + TrustMe, true, "https://maps.example.org/gis/wms")]
    [InlineData(TrustMe, true, "https://proxy.example.net/karten/wms")]
    [InlineData(TrustMe, false, "http://direct.example.com:8123/wms")]
    [InlineData(TrustOthers, true, "http://direct.example.com:8123/wms")]
    [InlineData("title: City", true, "http://direct.example.com:8123/wms")]
    public async Task Addresses_come_from_public_url_then_a_trusted_proxy_then_the_request(
        string settings,
        bool forwarded,
        string expected
    )
    {
        _ = database.ConnectionString;
        await using var server = await TestServer.StartAsync(Documents.WithLayers(Layers, $"server: {{ {settings} }}"));
        foreach (var (version, names) in new[] { ("1.3.0", W), ("1.1.1", XNamespace.None) })
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                "/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=" + version
            );
            request.Headers.Host = "direct.example.com:8123";
            if (forwarded)
            {
                request.Headers.Add("X-Forwarded-Proto", "https");
                request.Headers.Add("X-Forwarded-Host", "proxy.example.net");
                request.Headers.Add("X-Forwarded-Prefix", "/karten");
            }

            using var answer = await server.Client.SendAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            var root = (await Wms.ReadDocumentAsync(answer)).Root!;
            Assert.Equal(version, (string?)root.Attribute("version"));
            var operations = root.Element(names + "Capability")!.Element(names + "Request")!;
            foreach (var operation in new[] { "GetCapabilities", "GetMap" })
            {
                var address = (string?)
                    operations
                        .Element(names + operation)!
                        .Elements(names + "DCPType")
                        .Elements(names + "HTTP")
                        .Elements(names + "Get")
                        .Elements(names + "OnlineResource")
                        .Single()
                        .Attribute(Wms.Link + "href");
                Assert.Equal(expected, address?.TrimEnd('?'));
            }
        }
    }

    private async Task<XElement> ReadAsync()
    {
        var server = await city.GetAsync(database);
        var text = await server.Client.GetStringAsync(
            "/wms?SERVICE=WMS&REQUEST=GetCapabilities",
            TestContext.Current.CancellationToken
        );
        return XDocument.Parse(text).Root!;
    }

    private static Dictionary<string, XElement> Named(XElement root) =>
        root.Descendants(W + "Layer")
            .Where(layer => layer.Element(W + "Name") is not null)
            .ToDictionary(layer => layer.Element(W + "Name")!.Value);

    private static double[] Box(XElement layer, string crs = "EPSG:3857")
    {
        var box = Assert.Single(layer.Elements(W + "BoundingBox"), b => (string?)b.Attribute("CRS") == crs);
        return [.. new[] { "minx", "miny", "maxx", "maxy" }.Select(name => (double)box.Attribute(name)!)];
    }

    private static double[] Degrees(XElement layer)
    {
        var box = layer.Element(W + "EX_GeographicBoundingBox")!;
        string[] names = ["westBoundLongitude", "southBoundLatitude", "eastBoundLongitude", "northBoundLatitude"];
        Assert.Equal(
            ["westBoundLongitude", "eastBoundLongitude", "southBoundLatitude", "northBoundLatitude"], // schema order
            box.Elements().Select(element => element.Name.LocalName)
        );
        return [.. names.Select(name => (double)box.Element(W + name)!)];
    }

    /// <summary>The box contains the expected one and is at most <paramref name="outside"/> larger on each side.</summary>
    private static void AssertBox(double[] actual, double[] expected, double outside, double rounding)
    {
        Assert.InRange(actual[0], expected[0] - outside, expected[0] + rounding);
        Assert.InRange(actual[1], expected[1] - outside, expected[1] + rounding);
        Assert.InRange(actual[2], expected[2] - rounding, expected[2] + outside);
        Assert.InRange(actual[3], expected[3] - rounding, expected[3] + outside);
    }

    private static void AssertOrder(XElement parent, params string[] order)
    {
        var places = parent.Elements().Select(child => Array.IndexOf(order, child.Name.LocalName)).ToArray();
        Assert.DoesNotContain(-1, places);
        Assert.Equal(places.Order(), places);
    }

    private static double Longitude(double x) => x / 6378137 * 180 / Math.PI;

    private static double Latitude(double y) => Math.Atan(Math.Sinh(y / 6378137)) * 180 / Math.PI;
}
