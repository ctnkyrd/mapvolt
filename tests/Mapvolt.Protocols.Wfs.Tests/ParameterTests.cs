namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Section 13 of the specification, "Reading parameters". Upper and lower case: see OperationTests.</summary>
public sealed class ParameterTests
{
    private const int LongestQuery = 32 * 1024;
    private const string GetFeature = "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature";

    [Theory]
    [InlineData("&REQUEST=GetCapabilities")]
    [InlineData("&request=getcapabilities&Service=wfs")]
    [InlineData("&VERSION=2.0.0&version=2.0.0")]
    [InlineData("&ACCEPTVERSIONS=1.1.0,2.0.0&AcceptVersions=1.1.0,2.0.0")]
    public async Task Equal_repeats_count_once(string more)
    {
        await using var server = TestServer.Start();

        await server.GetDocumentAsync(TestServer.GetCapabilities + more);
    }

    [Theory]
    [InlineData(TestServer.GetCapabilities + "&request=GetFeature", "request")]
    [InlineData(TestServer.GetCapabilities + "&SERVICE=WMS", "service")]
    [InlineData(TestServer.GetCapabilities + "&VERSION=2.0.0&version=2.0.2", "version")]
    [InlineData(TestServer.GetCapabilities + "&ACCEPTVERSIONS=2.0.0&ACCEPTVERSIONS=1.1.0,2.0.0", "acceptversions")]
    [InlineData(GetFeature + "&TYPENAMES=parcels&typenames=roads", "typenames")]
    public async Task Different_values_are_an_error(string query, string name)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync(query);

        Assert.Equal(("InvalidParameterValue", name), (error.Code, error.Locator?.ToLowerInvariant()));
    }

    /// <summary>QGIS sends both names in one request, GDAL only the old one.</summary>
    [Fact]
    public async Task Typename_and_typenames_are_one_parameter()
    {
        await using var server = TestServer.Start();

        var equal = await server.GetErrorAsync(GetFeature + "&TYPENAMES=mapvolt:parcels&TYPENAME=mapvolt:parcels");
        var different = await server.GetErrorAsync(GetFeature + "&TYPENAMES=mapvolt:parcels&TYPENAME=mapvolt:roads");

        // With the part that builds GetFeature the first line becomes an answer.
        Assert.Equal(("OperationNotSupported", "GetFeature"), (equal.Code, equal.Locator));
        Assert.Equal("InvalidParameterValue", different.Code);
        Assert.Contains(different.Locator?.ToLowerInvariant(), new[] { "typename", "typenames" });
    }

    /// <summary>Also NAMESPACES of QGIS, and the optional parts of GetCapabilities that a server need not have.</summary>
    [Theory]
    [InlineData("&map=/a.map&foo=1&foo=2&=x&y&&")]
    [InlineData("&NAMESPACES=xmlns(a,http://a)&NAMESPACE=xmlns(b,http://b)&NAMESPACES=xmlns(c,http://c)")]
    [InlineData("&SECTIONS=FeatureTypeList&UPDATESEQUENCE=5&ACCEPTFORMATS=text/xml&LANGUAGE=tr")]
    [InlineData("&COUNT=x&STARTINDEX=-1&BBOX=1&SRSNAME=x&OUTPUTFORMAT=x&FILTER=x")] // GetFeature reads them
    public async Task Other_parameters_change_nothing(string more)
    {
        await using var server = TestServer.Start();
        var expected = await server.GetDocumentAsync();

        Assert.Equal(expected, await server.GetDocumentAsync(TestServer.GetCapabilities + more));
    }

    /// <summary>The question mark may count or not, so the test leaves one character open.</summary>
    [Fact]
    public async Task A_query_has_at_most_32_KB()
    {
        await using var server = TestServer.Start();
        static string Filled(int length) => (TestServer.GetCapabilities + "&x=").PadRight(length, 'a');

        await server.GetDocumentAsync(Filled(LongestQuery - 1));
        var error = await server.GetErrorAsync(Filled(LongestQuery + 1));

        Assert.Equal("InvalidParameterValue", error.Code);
        Assert.Matches("32[,. ]?768|32 KB", error.Text);
    }
}
