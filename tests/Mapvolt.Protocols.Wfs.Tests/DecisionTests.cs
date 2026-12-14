using System.Xml.Linq;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;
using static Mapvolt.Protocols.Wfs.Tests.SchemaRules;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Three decisions that came after the other tests.</summary>
public sealed class DecisionTests
{
    /// <summary>
    /// The offered systems are the two that every layer has and those of <c>server.crs</c>. What the WMS publishes is
    /// another list: in the sample EPSG:5254 is always in it.
    /// </summary>
    [Theory]
    [InlineData(5254, new[] { "EPSG:5254" }, "EPSG::5254")]
    [InlineData(5254, new[] { "EPSG:3857", "EPSG:5254" }, "EPSG::5254")]
    [InlineData(5254, new string[0], "EPSG::4326")]
    [InlineData(5254, new[] { "EPSG:2320" }, "EPSG::4326")]
    [InlineData(525, new[] { "EPSG:5254" }, "EPSG::4326")] // not a part of the text
    [InlineData(null, new[] { "EPSG:5254" }, "EPSG::4326")]
    public async Task An_unavailable_layer_takes_a_srid_that_server_crs_offers(int? srid, string[] crs, string expected)
    {
        await using var server = TestServer.Start();
        var off = Full().Without(["parcels"]);
        var parcels = off.Unavailable[0];
        parcels = parcels with { Definition = parcels.Definition with { Srid = srid } };

        var root = await server.GetCapabilitiesAsync(
            off with
            {
                Server = off.Server with { Crs = [.. crs] },
                Unavailable = [parcels],
            }
        );

        var type = root.Descendants(WfsNs + "FeatureType")
            .Single(type => type.Element(WfsNs + "Name")!.Value == "mapvolt:parcels");
        Assert.Equal($"urn:ogc:def:crs:{expected}", type.Element(WfsNs + "DefaultCRS")!.Value);
        // No system is named twice.
        var all = type.Elements().Where(e => e.Name.LocalName.EndsWith("CRS", StringComparison.Ordinal)).ToArray();
        Assert.Equal(all.Length, all.DistinctBy(e => e.Value).Count());
    }

    [Theory]
    [InlineData("RESOLVE", "local")]
    [InlineData("RESOLVE", "remote")]
    [InlineData("resolve", "all")]
    [InlineData("Resolve", "%3Cx%3E%01")]
    public async Task The_text_for_resolve_names_the_value_that_works(string name, string value)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync(
            $"SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels&{name}={value}"
        );

        Assert.Equal(("OptionNotSupported", name), (error.Code, error.Locator));
        Assert.EndsWith("Use RESOLVE=none.", error.Text, StringComparison.Ordinal);
    }

    /// <summary>2.0.2 is accepted, but the answer carries 2.0.0, so only that is announced.</summary>
    [Fact]
    public async Task Only_the_version_of_the_answer_is_announced()
    {
        await using var server = TestServer.Start();

        var root = SchemaRules.Check(
            await server.GetDocumentAsync(TestServer.GetCapabilities + "&ACCEPTVERSIONS=2.0.2")
        );

        var versions = root.Descendants(OwsNs + "Parameter")
            .Single(parameter => parameter.Attribute("name")!.Value == "AcceptVersions");
        Assert.Equal(["2.0.0"], versions.Descendants(OwsNs + "Value").Select(value => value.Value));
        Assert.DoesNotContain("2.0.2", root.ToString(SaveOptions.DisableFormatting), StringComparison.Ordinal);
    }
}
