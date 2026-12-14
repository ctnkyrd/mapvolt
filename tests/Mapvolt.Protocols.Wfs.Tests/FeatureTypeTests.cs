using System.Globalization;
using System.Xml.Linq;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;
using static Mapvolt.Protocols.Wfs.Tests.SchemaRules;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>The list of layers in the Capabilities.</summary>
public sealed class FeatureTypeTests
{
    private const string Urn4326 = "urn:ogc:def:crs:EPSG::4326";
    private const string Urn3857 = "urn:ogc:def:crs:EPSG::3857";
    private const string Urn5254 = "urn:ogc:def:crs:EPSG::5254";
    private const string Crs84 = "urn:ogc:def:crs:OGC:1.3:CRS84";

    private static XElement[] TypesOf(XElement root) =>
        [.. root.Elements(WfsNs + "FeatureTypeList").Elements(WfsNs + "FeatureType")];

    private static string[] NamesOf(XElement root) =>
        [.. TypesOf(root).Select(type => type.Element(WfsNs + "Name")!.Value)];

    private static XElement TypeOf(XElement root, string layer) =>
        TypesOf(root).Single(type => type.Element(WfsNs + "Name")!.Value == $"mapvolt:{layer}");

    private static string[] Names(IEnumerable<string> layers) => [.. layers.Select(layer => $"mapvolt:{layer}")];

    /// <summary>West, south, east, north, however the numbers are written. Null: the element is missing.</summary>
    private static string? BoxOf(XElement type)
    {
        if (type.Element(OwsNs + "WGS84BoundingBox") is not { } box)
        {
            return null;
        }
        var corners = box.Elements().Select(corner => corner.Value.Split(' ')).ToArray();
        Assert.All(corners, corner => Assert.Equal(2, corner.Length));
        var numbers = corners.SelectMany(corner => corner).Select(n => double.Parse(n, CultureInfo.InvariantCulture));
        return string.Join(' ', numbers.Select(n => n.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task Layers_for_wfs_with_a_key_are_listed_in_the_order_of_the_document()
    {
        await using var server = TestServer.Start();

        // Neither rivers, which are for WMS only, nor notes, which have no key.
        Assert.Equal(Names(Offered), NamesOf(await server.GetCapabilitiesAsync()));
    }

    [Fact]
    public async Task A_declared_key_without_a_unique_index_is_enough()
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync(
            Snapshot(null, Layer("a", key: ["x", "y"], keyIsUnique: false), Layer("b"))
        );

        Assert.Equal(Names(["a", "b"]), NamesOf(root));
    }

    /// <summary>A list without a layer is not valid (wfs.xsd wants one or more), so the list itself is left out.</summary>
    [Fact]
    public async Task Without_an_offered_layer_there_is_no_list()
    {
        await using var server = TestServer.Start();
        foreach (
            var snapshot in new[]
            {
                Snapshot(null),
                Snapshot(null, Layer("rivers", services: LayerServices.Wms), Layer("notes", key: [])),
            }
        )
        {
            Assert.Null((await server.GetCapabilitiesAsync(snapshot)).Element(WfsNs + "FeatureTypeList"));
        }
    }

    /// <summary>The place of an unavailable layer counts all layers of the document, also those that WFS never shows.</summary>
    [Fact]
    public async Task Every_outage_keeps_the_layers_in_their_order()
    {
        await using var server = TestServer.Start();
        string[] all = ["lakes", "rivers", "ponds", "parcels", "offices", "roads"];
        for (var outage = 1; outage < 1 << all.Length; outage++)
        {
            string[] off = [.. all.Where((_, i) => (outage >> i & 1) == 1)];
            foreach (var extentKnown in new[] { true, false })
            {
                var names = NamesOf(await server.GetCapabilitiesAsync(Full().Without(off, extentKnown)));
                Assert.Equal(Names(Offered), names);
            }
        }
    }

    /// <summary>Nobody knows the key during an outage. The operator has read the warning about it before.</summary>
    [Fact]
    public async Task A_layer_without_a_key_is_listed_only_while_it_cannot_be_read()
    {
        await using var server = TestServer.Start();

        var off = NamesOf(await server.GetCapabilitiesAsync(Full().Without(["notes"])));
        var back = NamesOf(await server.GetCapabilitiesAsync(Full()));

        Assert.Equal(Names(["lakes", "ponds", "notes", "parcels", "offices", "roads"]), off);
        Assert.Equal(Names(Offered), back);
    }

    [Fact]
    public async Task An_unavailable_layer_keeps_what_is_known_about_it()
    {
        await using var server = TestServer.Start();
        var before = await server.GetCapabilitiesAsync(Full());

        var known = await server.GetCapabilitiesAsync(Full().Without(["ponds", "parcels"]));
        var unknown = await server.GetCapabilitiesAsync(Full().Without(["ponds", "parcels"], extentKnown: false));

        foreach (var root in new[] { known, unknown })
        {
            var ponds = TypeOf(root, "ponds");
            Assert.Equal("Ponds of the city", ponds.Element(WfsNs + "Title")!.Value);
            Assert.Equal("Small water.", ponds.Element(WfsNs + "Abstract")!.Value);
            // Nobody knows the CRS of the table now.
            var parcels = TypeOf(root, "parcels");
            Assert.Equal(Urn4326, parcels.Element(WfsNs + "DefaultCRS")!.Value);
            Assert.Equal([Urn3857, Crs84], OtherCrsOf(parcels));
        }
        Assert.Equal("28 39 29.125 40", BoxOf(TypeOf(known, "parcels")));
        Assert.Null(BoxOf(TypeOf(unknown, "parcels")));
        // The other layers do not change.
        foreach (var layer in new[] { "lakes", "offices", "roads" })
        {
            Assert.Equal(TypeOf(before, layer).ToString(), TypeOf(unknown, layer).ToString());
        }
    }

    /// <summary>The document may name the system of the table. It counts only if WFS offers it for every layer.</summary>
    [Theory]
    [InlineData(3857, Urn3857, new[] { Urn4326, Crs84 })]
    [InlineData(4326, Urn4326, new[] { Urn3857, Crs84 })]
    [InlineData(2320, Urn4326, new[] { Urn3857, Crs84 })]
    public async Task An_unavailable_layer_takes_the_srid_of_the_document(int srid, string first, string[] others)
    {
        await using var server = TestServer.Start();
        var off = Full().Without(["parcels"]);
        var parcels = off.Unavailable[0];
        parcels = parcels with { Definition = parcels.Definition with { Srid = srid } };

        var type = TypeOf(await server.GetCapabilitiesAsync(off with { Unavailable = [parcels] }), "parcels");

        Assert.Equal(first, type.Element(WfsNs + "DefaultCRS")!.Value);
        Assert.Equal(others, OtherCrsOf(type));
    }

    /// <summary>
    /// Only the form as a URN: QGIS takes the form from here and then swaps the axes by the definition. The CRSs that
    /// the WMS publishes do not count; in the sample EPSG:5254 is one of them.
    /// </summary>
    [Theory]
    [InlineData("lakes", Urn3857, new[] { Urn4326, Crs84 })]
    [InlineData("ponds", Urn4326, new[] { Urn3857, Crs84 })]
    [InlineData("parcels", Urn5254, new[] { Urn3857, Urn4326, Crs84 })]
    public async Task The_crs_of_the_table_comes_first(string layer, string first, string[] others)
    {
        await using var server = TestServer.Start();

        var type = TypeOf(await server.GetCapabilitiesAsync(), layer);

        Assert.Equal(first, type.Element(WfsNs + "DefaultCRS")!.Value);
        Assert.Equal(others, OtherCrsOf(type));
    }

    /// <summary>No table has this system today: PostGIS counts by numbers. Its name is known all the same.</summary>
    [Fact]
    public async Task A_table_in_CRS_84_has_the_name_of_that_system_and_has_it_once()
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync(Samples.Snapshot(null, Samples.Layer("a", GeometryPages.Crs84)));

        var type = TypeOf(root, "a");
        Assert.Equal(Crs84, type.Element(WfsNs + "DefaultCRS")!.Value);
        Assert.Equal([Urn3857, Urn4326], OtherCrsOf(type));
    }

    /// <summary>Sorted: no rule says in which order they stand.</summary>
    private static IEnumerable<string> OtherCrsOf(XElement type) =>
        type.Elements(WfsNs + "OtherCRS").Select(crs => crs.Value).Order(StringComparer.Ordinal);

    [Fact]
    public async Task The_box_has_longitude_first()
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync();

        Assert.Equal("26.5 36.25 30 38", BoxOf(TypeOf(root, "lakes")));
        Assert.Equal("-5.5 -4.25 3 2", BoxOf(TypeOf(root, "ponds")));
        Assert.Equal("28 39 29.125 40", BoxOf(TypeOf(root, "parcels"))); // not the numbers of the table
    }

    /// <summary>The snapshot then holds the world, which would send "zoom to layer" anywhere.</summary>
    [Fact]
    public async Task A_box_that_nobody_knows_is_left_out()
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync(
            Snapshot(null, Layer("a", Tm30), Layer("b", Wgs84, new(1, 2, 3, 4)))
        );

        Assert.Null(BoxOf(TypeOf(root, "a")));
        Assert.Equal("1 2 3 4", BoxOf(TypeOf(root, "b")));
    }

    /// <summary>The formats are those of GetFeature for every layer, so a layer does not repeat them.</summary>
    [Fact]
    public async Task No_layer_has_formats_of_its_own()
    {
        await using var server = TestServer.Start();

        Assert.Empty((await server.GetCapabilitiesAsync()).Descendants(WfsNs + "OutputFormats"));
    }

    /// <summary>GDAL takes the last attribute of FeatureType for the namespace, so nothing else may stand there.</summary>
    [Theory]
    [InlineData(null, "urn:mapvolt:features")]
    [InlineData("https://maps.example.org/gis/features", "https://maps.example.org/gis/features")]
    [InlineData("https://maps.example.org/?a=1&b=2", "https://maps.example.org/?a=1&b=2")]
    public async Task A_layer_has_one_attribute_the_namespace_of_its_name(string? configured, string expected)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full() with { Server = Server(featureNamespace: configured) };

        var document = await server.GetDocumentAsync();

        var tags = StartTags(document, "wfs:FeatureType");
        Assert.Equal(Offered.Length, tags.Length);
        Assert.All(tags, tag => Assert.Equal($"xmlns:mapvolt=\"{expected.Replace("&", "&amp;")}\"", tag));
        Assert.All(TypesOf(Check(document)), type =>
            Assert.Equal(expected, type.Element(WfsNs + "Name")!.GetNamespaceOfPrefix("mapvolt")?.NamespaceName)
        );
    }

    [Fact]
    public async Task A_layer_without_a_title_shows_its_name()
    {
        await using var server = TestServer.Start();

        var type = TypeOf(await server.GetCapabilitiesAsync(Snapshot(null, Layer("roads", title: ""))), "roads");

        Assert.Equal("roads", type.Element(WfsNs + "Title")?.Value);
        Assert.Equal("", type.Element(WfsNs + "Abstract")?.Value ?? "");
    }

    /// <summary>U+0001 cannot stand in XML, not even escaped. One character replaces it; which one is left open.</summary>
    [Fact]
    public async Task Texts_of_the_document_arrive_as_they_are()
    {
        const string Text = "İl <sınırı> & \"ğ\" ]]> 🗺 ";
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync(
            Snapshot(Server(title: $"1{Text}\u0001."), Layer("a", title: $"2{Text}\u0001.", text: $"3{Text}\u0001."))
        );

        Assert.Equal($"1{Text}?.", Seen(root.Element(OwsNs + "ServiceIdentification")!.Element(OwsNs + "Title")));
        Assert.Equal($"2{Text}?.", Seen(TypeOf(root, "a").Element(WfsNs + "Title")));
        Assert.Equal($"3{Text}?.", Seen(TypeOf(root, "a").Element(WfsNs + "Abstract")));

        static string? Seen(XElement? element) => element?.Value.Replace('�', '?');
    }
}
