using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;
using static Mapvolt.Protocols.Wfs.Tests.SchemaRules;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Odd values that the configuration accepts, or a host may give. None may take the document away.</summary>
public sealed class EdgeTests
{
    /// <summary>XML 1.0 cannot hold these, not even escaped. U+FFFE in a namespace passes the configuration.</summary>
    [Theory]
    [InlineData(0x0001)]
    [InlineData(0xFFFE)]
    [InlineData(0xD83D)] // half a pair; a string could not carry it in an attribute
    public async Task A_character_that_xml_cannot_hold_takes_nothing_away(int code)
    {
        var odd = (char)code;
        await using var server = TestServer.Start();
        server.PublicAddress = (_, _) => $"http://a.example/{odd}b";

        var root = await server.GetCapabilitiesAsync(
            Snapshot(Server(featureNamespace: $"urn:a:{odd}b"), Layer("parcels"))
        );

        var href = root.Descendants(OwsNs + "Get").First().Attribute(XlinkNs + "href")!.Value;
        Assert.Matches("^http://a[.]example/.b/wfs[?]$", href);
        var name = root.Descendants(WfsNs + "Name").Single();
        Assert.Matches("^urn:a:.b$", name.GetNamespaceOfPrefix("mapvolt")!.NamespaceName);
    }

    /// <summary>The text of the host goes into the report as it is. Then the report must not fail on it.</summary>
    [Fact]
    public async Task An_odd_text_of_our_own_still_gives_a_report()
    {
        await using var server = TestServer.Start();
        server.PublicAddress = (_, _) => throw new MapvoltException(ErrorKind.Busy, "Busy <&> \u0001\uD83D.");

        var error = await server.GetErrorAsync(TestServer.GetCapabilities, 503);

        Assert.Matches("^Busy <&> ..[.]$", error.Text);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("\u00A0")]
    public async Task A_title_of_spaces_counts_as_none(string title)
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync(Snapshot(null, Layer("roads", title: title)));

        Assert.Equal("roads", root.Descendants(WfsNs + "Title").Single().Value);
    }

    [Theory]
    [InlineData("1.1.0, 2.0.0")]
    [InlineData(" 2.0.0 ,1.1.0")]
    [InlineData(",2.0.0,")]
    public async Task Spaces_and_empty_places_in_the_list_of_versions_do_not_hide_2_0_0(string versions)
    {
        await using var server = TestServer.Start();

        await server.GetDocumentAsync($"{TestServer.GetCapabilities}&ACCEPTVERSIONS={Uri.EscapeDataString(versions)}");
    }

    [Fact]
    public async Task A_layer_with_one_point_has_a_box_without_a_size()
    {
        await using var server = TestServer.Start();

        var root = await server.GetCapabilitiesAsync(Snapshot(null, Layer("a", Wgs84, new(29.5, -0.25, 29.5, -0.25))));

        var box = root.Descendants(OwsNs + "WGS84BoundingBox").Single();
        Assert.Equal(["29.5 -0.25", "29.5 -0.25"], box.Elements().Select(corner => corner.Value));
    }
}
