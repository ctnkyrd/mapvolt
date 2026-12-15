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

        using var equal = await server.GetAsync(GetFeature + "&TYPENAMES=mapvolt:parcels&TYPENAME=mapvolt:parcels");
        var different = await server.GetErrorAsync(GetFeature + "&TYPENAMES=mapvolt:parcels&TYPENAME=mapvolt:roads");

        Assert.Equal(200, (int)equal.StatusCode);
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

    private const string TooLong =
        "The limit is 32768 (32 KB). Use a filter with fewer values, for example fewer categories, or put the selection into the filter of the layer on the server.";

    /// <summary>Test 29: the request of gdal313-where-in-250, 37,517 characters with its question mark.</summary>
    [Fact]
    public async Task A_long_filter_of_gdal_learns_its_length_and_the_way_out()
    {
        await using var server = TestServer.Start();
        var query = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "filters", "gdal313-where-in-250.query"),
            TestContext.Current.CancellationToken
        );

        var error = await server.GetErrorAsync(query);

        Assert.Equal(
            new OwsError(
                "InvalidParameterValue",
                "filter",
                $"The query has 37517 characters, FILTER 37417 of them. {TooLong}"
            ),
            error
        );
    }

    /// <summary>The length comes before everything else, also before SERVICE. FILTER counts as sent.</summary>
    [Theory]
    [InlineData(20_000, 13_000, "filter")]
    [InlineData(13_000, 20_000, null)]
    public async Task The_locator_is_filter_only_if_filter_is_the_longest_parameter(
        int filter,
        int other,
        string? locator
    )
    {
        await using var server = TestServer.Start();
        var query = $"SERVICE=WMS&REQUEST=GetFeature&FILTER={new string('a', filter)}&x={new string('b', other)}";

        var error = await server.GetErrorAsync(query);

        Assert.Equal(
            new OwsError(
                "InvalidParameterValue",
                locator,
                $"The query has {query.Length + 1} characters, FILTER {filter} of them. {TooLong}"
            ),
            error
        );
    }
}
