namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Mapvolt speaks 2.0.0 only. Negotiation as in OGC 06-121r3, 7.3.2 and D.11.</summary>
public sealed class VersionTests
{
    private const string OnlyVersion2 = "Mapvolt serves WFS 2.0.0. Use version=2.0.0, typenames= and count=.";

    [Theory]
    [InlineData("")]
    [InlineData("&VERSION=")]
    [InlineData("&VERSION=2.0.0")]
    [InlineData("&VERSION=2.0.2")]
    [InlineData("&ACCEPTVERSIONS=2.0.0")]
    [InlineData("&ACCEPTVERSIONS=2.0.0,1.1.0,1.0.0")] // QGIS
    [InlineData("&ACCEPTVERSIONS=2.0.0%2C1.1.0%2C1.0.0")]
    [InlineData("&ACCEPTVERSIONS=1.0.0,1.1.0,2.0.0")]
    [InlineData("&acceptversions=1.1.0,2.0.0,3.0.0")]
    [InlineData("&ACCEPTVERSIONS=2.0.2")]
    [InlineData("&ACCEPTVERSIONS=1.1.0,2.0.2")]
    [InlineData("&ACCEPTVERSIONS=")]
    [InlineData("&ACCEPTVERSIONS=&VERSION=2.0.0")]
    // The list wins.
    [InlineData("&ACCEPTVERSIONS=2.0.0&VERSION=1.1.0")]
    [InlineData("&VERSION=x&ACCEPTVERSIONS=1.1.0,2.0.0")]
    public async Task Capabilities_are_2_0_0(string versions)
    {
        await using var server = TestServer.Start();

        var root = SchemaRules.Check(await server.GetDocumentAsync(TestServer.GetCapabilities + versions));

        Assert.Equal("2.0.0", root.Attribute("version")?.Value);
    }

    [Theory]
    [InlineData("&ACCEPTVERSIONS=1.1.0")]
    [InlineData("&ACCEPTVERSIONS=1.1.0,1.0.0")]
    [InlineData("&ACCEPTVERSIONS=3.0.0")]
    [InlineData("&ACCEPTVERSIONS=12.0.0,2.0.01")] // the text 2.0.0 is in it, the version is not
    [InlineData("&ACCEPTVERSIONS=x")]
    [InlineData("&ACCEPTVERSIONS=1.1.0&VERSION=2.0.0")]
    public async Task A_list_without_2_0_0_is_refused(string versions)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync(TestServer.GetCapabilities + versions);

        Assert.Equal("VersionNegotiationFailed", error.Code);
        Assert.Null(error.Locator); // OGC 06-121r3, table 25
        Assert.Contains("2.0.0", error.Text, StringComparison.Ordinal);
    }

    /// <summary>Every other version, and what is no version, gets the sentence that cures it.</summary>
    [Theory]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.0.0")] // OWSLib by default
    [InlineData("REQUEST=GetCapabilities&VERSION=1.1.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.1")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.x")]
    [InlineData("REQUEST=GetCapabilities&VERSION=3.0.0")]
    [InlineData("REQUEST=GetCapabilities&VERSION=abc")]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.1.0&ACCEPTVERSIONS=")]
    [InlineData("REQUEST=DescribeFeatureType&VERSION=1.1.0&TYPENAME=mapvolt:parcels")]
    [InlineData("REQUEST=GetFeature&VERSION=1.0.0&TYPENAME=parcels")]
    [InlineData("REQUEST=GetFeature&version=abc&TYPENAMES=parcels")]
    // The version comes before an option that is refused.
    [InlineData("REQUEST=GetFeature&VERSION=1.1.0&TYPENAME=parcels&MAXFEATURES=10&CQL_FILTER=a")]
    // The example that OpenLayers shows for vector data.
    [InlineData(
        "service=WFS&version=1.1.0&request=GetFeature&typename=mapvolt:parcels&outputFormat=application/json"
            + "&srsname=EPSG:3857&bbox=3200000,4800000,3300000,5050000,EPSG:3857"
    )]
    public async Task Another_version_is_told_what_to_send(string query)
    {
        await using var server = TestServer.Start();

        Assert.Equal(new OwsError("InvalidParameterValue", "version", OnlyVersion2), await server.GetErrorAsync(query));
    }
}
