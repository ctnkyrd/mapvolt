using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>Capabilities keep a layer that cannot be drawn now, and tell clients not to keep the document.</summary>
public sealed class UnavailableLayerCapabilitiesTests
{
    private static readonly string[] _all = ["lakes", "parcels", "ponds", "offices", "roads"];

    /// <summary>The layers of a document in its order, the root first. A layer without a name has the name "".</summary>
    private static (string Name, string[] Boxes, string[] Others)[] LayersOf(XDocument document)
    {
        // The children of a layer as capabilities_1_3_0.xsd and the DTD of 1.1.1 want them.
        const string Form =
            "^(Name )?Title (Abstract )?((CRS )+EX_Geographic|(SRS )+LatLon)BoundingBox (BoundingBox )+(Style )*"
            + "((MinScaleDenominator )?(MaxScaleDenominator )?|ScaleHint )(Layer )*$";
        return [.. document.Descendants().Where(element => element.Name.LocalName == "Layer").Select(Read)];

        static (string, string[], string[]) Read(XElement layer)
        {
            Assert.Matches(Form, string.Concat(layer.Elements().Select(child => child.Name.LocalName + " ")));
            var name = layer.Elements().FirstOrDefault(child => child.Name.LocalName == "Name")?.Value ?? "";
            var parts = layer.Elements().ToLookup(child => child.Name.LocalName.EndsWith("BoundingBox"));
            return (name, [.. parts[true].Select(Box)], [.. parts[false].Select(child => child.ToString())]);
        }

        static string Box(XElement box) =>
            string.Join(' ', box.Elements().Select(e => e.Value).Concat(box.Attributes().Select(a => a.Value)));
    }

    /// <summary>
    /// Place, texts, styles, scale range and, with a known extent, the boxes of the layer and of the root are those of
    /// the document in which every layer can be drawn. The older tests check that one against schema and DTD.
    /// </summary>
    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task With_known_extents_an_outage_changes_nothing_in_the_document(string version)
    {
        await using var server = TestServer.Start();
        var expected = await server.ReadCapabilitiesAsync(Full(), version);
        Assert.Equal(["", "lakes", "parcels", "ponds", "roads"], LayersOf(expected).Select(layer => layer.Name));
        for (var outage = 1; outage < 1 << _all.Length; outage++)
        {
            string[] off = [.. _all.Where((_, i) => (outage >> i & 1) == 1)];
            var document = await server.ReadCapabilitiesAsync(Full().Without(off), version);
            Assert.True(expected.ToString() == document.ToString(), $"Without {string.Join(", ", off)}:\n{document}");
        }
    }

    /// <summary>The world and the areas of use in the axis order of the version, and the box around all but the lakes.</summary>
    [Theory]
    [InlineData("1.3.0", "-180 180 -90 90", "3900000 200000 4700000 800000", "-90 -180 90 180", "27 45 37 41")]
    [InlineData("1.1.1", "-180 -90 180 90", "200000 3900000 800000 4700000", "-180 -90 180 90", "27 37 45 41")]
    public async Task Unknown_extents_are_global(string version, string world, string tm30, string wgs84, string root)
    {
        const string Mercator = "-20037508.342789244 -20037508.342789244 20037508.342789244 20037508.342789244";
        string[] everywhere = [world, $"EPSG:3857 {Mercator}", $"EPSG:5254 {tm30}", $"EPSG:4326 {wgs84}"];
        await using var server = TestServer.Start();
        async Task<(string, string[] Boxes, string[] Others)[]> Read(Snapshot snapshot) =>
            LayersOf(await server.ReadCapabilitiesAsync(snapshot, version));
        var before = await Read(Full());
        var never = await Read(Full().Without(["lakes"]) with { Unavailable = [] });

        var layers = await Read(Full().Without(["lakes"], extentKnown: false));
        Assert.Equal(everywhere, layers[1].Boxes);
        Assert.Equal(before[1].Others, layers[1].Others);
        Assert.Equal(root, layers[0].Boxes[0]);
        Assert.Equal(never[0].Boxes, layers[0].Boxes);

        // Nothing is known: the world everywhere. Then only the extent of the roads, which cannot be drawn either.
        var off = Full().Without(_all, extentKnown: false);
        layers = await Read(off);
        Assert.Equal(5, layers.Length);
        Assert.All(layers, layer => Assert.Equal(everywhere, layer.Boxes));
        layers = await Read(off with { Unavailable = off.Unavailable.SetItem(4, Full().Without(_all).Unavailable[4]) });
        Assert.Equal(before[4].Boxes, layers[0].Boxes);
    }

    /// <summary>
    /// SHA-256 of the documents that commit 042fb57 wrote, before WMS knew unavailable layers. One layer has no extent,
    /// so the root shows the world. Without EPSG:3857, whose numbers can differ in the last bit between processors.
    /// </summary>
    [Theory]
    [InlineData("1.3.0", "4092934f0d03e975878866955134c17efd1bbb989c6af7a451182974fe91d7fb")]
    [InlineData("1.1.1", "9f449808baa8ee4179c5a6e222d70ec6119db618433e72635948197824f3d64a")]
    public async Task Without_an_outage_the_document_is_byte_for_byte_as_before(string version, string sha256)
    {
        await using var server = TestServer.Start();
        var odd = Samples.Layer("odd", FakeProjection.Wgs84, null, "default");
        var full = Full() with { Server = Samples.Server(publicUrl: "https://maps.example.org") };
        full = full with { InOrder = full.InOrder.Add(odd) };
        server.Snapshots.Current = Samples.WithCrs(full, FakeProjection.Wgs84, FakeProjection.Tm30);

        using var response = await server.GetAsync(Capabilities(version));
        var bytes = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Assert.True(sha256 == actual, $"{actual}\n{Encoding.UTF8.GetString(bytes)}");
    }

    // ---- Cache-Control: QGIS keeps a document without an expiry date for 24 hours ----

    /// <summary>Without <c>server.public_url</c> the addresses come from the request, so only the client may keep them.</summary>
    private const string Normal = "private, max-age=60";

    private static async Task CheckCacheAsync(Snapshot snapshot, string expected)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = snapshot;
        foreach (var query in new[] { "1.3.0", "1.1.1", "1.1.1&FORMAT=text/xml", "1.3.0" }) // the last one is kept
        {
            using var response = await server.GetAsync(Capabilities(query));
            Assert.Equal(200, (int)response.StatusCode);
            TestServer.AssertCache(expected, response);
        }
    }

    [Fact]
    public async Task During_an_outage_nobody_keeps_the_document()
    {
        await CheckCacheAsync(Full(), Normal);
        await CheckCacheAsync(Full().Without(["lakes"]), "no-store");
        await CheckCacheAsync(Full().Without(["lakes"], extentKnown: false), "no-store");
        await CheckCacheAsync(Full().Without(_all), "no-store");
    }

    /// <summary>Decided on 14 December 2026: an unknown extent counts, also that of a layer that can be drawn.</summary>
    [Fact]
    public Task An_unknown_extent_of_a_layer_that_can_be_drawn_counts_too() =>
        CheckCacheAsync(Samples.Snapshot(null, Samples.Layer("odd", FakeProjection.Tm30, null, "a")), "no-store");

    /// <summary>Decided on 14 December 2026: a layer only for WFS does not count, the document does not show it.</summary>
    [Fact]
    public Task A_layer_without_wms_does_not_count() =>
        CheckCacheAsync(Full().Without(["offices"], extentKnown: false), Normal);

    /// <summary>The revision stays the same when a layer is lost or comes back. Only the snapshot is another one.</summary>
    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task Documents_headers_and_maps_follow_the_snapshot_there_and_back(string version)
    {
        await using var server = TestServer.Start();
        var (full, off) = (Full(), Full().Without(["lakes"], extentKnown: false));
        var documents = new List<string>();
        foreach (var snapshot in new[] { full, off, full, off, Full() })
        {
            server.Snapshots.Current = snapshot;
            using var capabilities = await server.GetAsync(Capabilities(version));
            using var map = await server.GetAsync(Map(version, "parcels,lakes"));
            var outage = !snapshot.Unavailable.IsEmpty;
            TestServer.AssertCache(outage ? "no-store" : Normal, capabilities);
            Assert.Equal("17", capabilities.Headers.GetValues("Mapvolt-Revision").Single());
            Assert.Equal(outage ? 503 : 200, (int)map.StatusCode);
            documents.Add(await capabilities.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        Assert.NotEqual(documents[0], documents[1]);
        Assert.Equal([documents[0], documents[1], documents[0], documents[1], documents[0]], documents);
    }
}
