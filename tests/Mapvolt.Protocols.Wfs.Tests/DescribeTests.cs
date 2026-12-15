using System.Xml.Linq;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Which layers DescribeFeatureType shows, and its errors. The bytes are in <see cref="SchemaTests"/>.</summary>
public sealed class DescribeTests
{
    public static readonly XNamespace XsdNs = "http://www.w3.org/2001/XMLSchema";

    /// <summary>The layers of a schema in its order, separated by commas. Each has one element and one type.</summary>
    private static string LayersOf(string schema)
    {
        var root = XDocument.Parse(schema).Root!;
        var names = root.Elements(XsdNs + "element").Select(element => element.Attribute("name")!.Value).ToArray();
        Assert.Equal(
            names.Select(name => $"{name}Type"),
            root.Elements(XsdNs + "complexType").Select(type => type.Attribute("name")!.Value)
        );
        return string.Join(',', names);
    }

    [Theory]
    [InlineData("")]
    [InlineData("&TYPENAMES=")]
    [InlineData("&TYPENAMES=&TYPENAME=&OUTPUTFORMAT=")]
    public async Task Without_names_all_layers_are_there_in_the_order_of_the_document(string more)
    {
        await using var server = TestServer.Start();

        Assert.Equal(string.Join(',', Offered), LayersOf(await server.GetSchemaAsync(more)));
    }

    [Theory]
    [InlineData("parcels", "parcels")]
    [InlineData("mapvolt:parcels", "parcels")]
    [InlineData("roads,mapvolt:parcels,lakes", "roads,parcels,lakes")]
    [InlineData("roads%2Cmapvolt%3Aparcels", "roads,parcels")]
    [InlineData("roads,parcels,mapvolt:roads,lakes,parcels", "roads,parcels,lakes")]
    public async Task A_list_is_answered_in_its_order_and_each_layer_once(string names, string expected)
    {
        await using var server = TestServer.Start();

        foreach (
            var more in new[] { $"&TYPENAMES={names}", $"&typename={names}", $"&TYPENAME={names}&TYPENAMES={names}" }
        )
        {
            Assert.Equal(expected, LayersOf(await server.GetSchemaAsync(more)));
        }
    }

    [Fact]
    public async Task Two_different_lists_are_an_error()
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync($"{TestServer.DescribeFeatureType}&TYPENAMES=parcels&TYPENAME=roads");

        Assert.Equal(("InvalidParameterValue", "typenames"), (error.Code, error.Locator));
    }

    /// <summary>A layer that WFS does not offer gets the sentence of one that does not exist.</summary>
    [Theory]
    [InlineData("nothing", "nothing")]
    [InlineData("mapvolt:nothing", "mapvolt:nothing")]
    [InlineData("rivers", "rivers")] // for WMS only
    [InlineData("notes", "notes")] // has no key
    [InlineData("Parcels", "Parcels")]
    [InlineData("parcels,nothing,roads", "nothing")]
    [InlineData(",", "")]
    [InlineData("parcels,", "")]
    [InlineData("parcels,,roads", "")]
    [InlineData("%C4%B0l%C3%A7e%20%3C%26%3E%01", "İlçe <&>?")]
    [InlineData("12345678901234567890123456789012345678901", "1234567890123456789012345678901234567890...")]
    public async Task An_unknown_or_empty_name_is_an_error(string names, string shown)
    {
        await using var server = TestServer.Start();

        Assert.Equal(
            new OwsError(
                "InvalidParameterValue",
                "typenames",
                $"TYPENAMES contains '{shown}', which is not a layer of this service. "
                    + "Use the names listed by GetCapabilities; upper and lower case matter."
            ),
            await server.GetErrorAsync($"{TestServer.DescribeFeatureType}&TYPENAMES={names}")
        );
    }

    /// <summary>A schema without it would look complete.</summary>
    [Theory]
    [InlineData("parcels", "&TYPENAMES=parcels")]
    [InlineData("parcels", "&TYPENAMES=roads,mapvolt:parcels")]
    [InlineData("parcels", "")]
    [InlineData("notes", "&TYPENAMES=notes")] // nobody knows now that it has no key
    [InlineData("notes", "")]
    public async Task A_layer_that_is_away_is_503_and_named(string away, string more)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full().Without([away], extentKnown: false);

        var error = await server.GetErrorAsync(TestServer.DescribeFeatureType + more, 503);

        Assert.Equal(("NoApplicableCode", null), (error.Code, error.Locator));
        Assert.Matches($@"\b{away}\b", error.Text);
    }

    [Fact]
    public async Task A_layer_that_is_away_does_not_touch_the_others()
    {
        await using var server = TestServer.Start();
        var (all, two) = (await server.GetSchemaAsync(), await server.GetSchemaAsync("&TYPENAMES=roads,lakes"));

        Assert.Equal(two, await server.GetSchemaAsync("&TYPENAMES=roads,lakes", Full().Without(["parcels", "notes"])));
        Assert.Equal(all, await server.GetSchemaAsync(snapshot: Full().Without(["rivers"]))); // for WMS only
        Assert.Equal(all, await server.GetSchemaAsync(snapshot: Full()));
    }

    /// <summary>A mistake of the client does not go away by waiting, so it is told first.</summary>
    [Theory]
    [InlineData("&TYPENAMES=parcels,nothing", "typenames")]
    [InlineData("&OUTPUTFORMAT=x&TYPENAMES=parcels,nothing", "typenames")]
    [InlineData("&OUTPUTFORMAT=x&TYPENAMES=parcels", "outputformat")]
    [InlineData("&OUTPUTFORMAT=x", "outputformat")]
    public async Task Unknown_names_come_first_then_the_format_then_the_outage(string more, string locator)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full().Without(["parcels"]);

        var error = await server.GetErrorAsync(TestServer.DescribeFeatureType + more);

        Assert.Equal(("InvalidParameterValue", locator), (error.Code, error.Locator));
    }

    /// <summary>A plus sign in an address arrives as a space.</summary>
    [Theory]
    [InlineData("application/gml%2Bxml;%20version=3.2")]
    [InlineData("application/gml+xml;%20version=3.2")]
    [InlineData("application/gml%2Bxml;version=3.2")]
    [InlineData("Application/GML%2BXML;+Version=3.2")]
    [InlineData("text/xml;%20subtype=gml/3.2")]
    [InlineData("text/xml;+subtype=gml/3.2")]
    [InlineData("gml32")]
    [InlineData("GML32")]
    public async Task The_format_is_gml(string format)
    {
        await using var server = TestServer.Start();

        Assert.Equal(await server.GetSchemaAsync(), await server.GetSchemaAsync($"&OUTPUTFORMAT={format}"));
    }

    /// <summary>GDAL sends the name that its user gave for the features here too.</summary>
    [Theory]
    [InlineData("application/json")]
    [InlineData("application/geo%2Bjson")]
    [InlineData("geojson")]
    [InlineData("application/gml%2Bxml;%20version=3.1")]
    [InlineData("application/gml%2Bxml;%20version=3.21")]
    [InlineData("text/xml")]
    [InlineData("text/xml;%20subtype=gml/3.1.1")]
    [InlineData("gml3")]
    [InlineData("%3Cx%3E%01")]
    public async Task Another_format_is_an_error(string format)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync($"{TestServer.DescribeFeatureType}&OUTPUTFORMAT={format}");

        Assert.Equal(("InvalidParameterValue", "outputformat"), (error.Code, error.Locator));
        Assert.Contains("application/gml+xml; version=3.2", error.Text, StringComparison.Ordinal);
    }
}
