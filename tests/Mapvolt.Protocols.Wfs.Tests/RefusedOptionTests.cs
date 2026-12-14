namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Parameters that other servers know and that would change the result. GetFeature refuses them: ignoring a filter
/// returns the whole layer, and nobody notices.
/// </summary>
public sealed class RefusedOptionTests
{
    private const string GetFeature = "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels";

    private static readonly string[] _names =
    [
        "QUERY",
        "CQL_FILTER",
        "FEATUREID",
        "RESOURCEID",
        "MAXFEATURES",
        "SORTBY",
        "VIEWPARAMS",
        "STOREDQUERY_ID",
        "ALIASES",
    ];

    public static TheoryData<string, string> Refused =>
        [
            .. _names.Select(name => (name, "1")),
            ("RESOLVE", "local"),
            ("RESOLVE", "remote"),
            ("RESOLVE", "all"),
            // As OWSLib and others write them.
            ("query", "%3Cfes%3AFilter%2F%3E"),
            ("cql_filter", "status%3D%27open%27"),
            ("featureid", "parcels.1"),
            ("maxFeatures", "50"),
            ("sortBy", "name+D"),
            ("storedQuery_Id", "urn:ogc:def:query:OGC-WFS::GetFeatureById"),
        ];

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task An_option_that_would_change_the_result_is_refused(string name, string value)
    {
        await using var server = TestServer.Start();

        // First and last in the query, so that its place does not matter.
        foreach (var query in new[] { $"{GetFeature}&{name}={value}", $"{name}={value}&{GetFeature}" })
        {
            var error = await server.GetErrorAsync(query);

            Assert.Equal(("OptionNotSupported", name), (error.Code, error.Locator));
            Assert.Contains(name, error.Text, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>The name stands alone in the text: CQL_FILTER does not count as FILTER.</summary>
    [Theory]
    [InlineData("QUERY", "FILTER")]
    [InlineData("CQL_FILTER", "FILTER")]
    [InlineData("MAXFEATURES", "COUNT")]
    public async Task The_text_names_the_replacement(string name, string replacement)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync($"{GetFeature}&{name}=1");

        Assert.Matches($@"(?<!\w){replacement}(?!\w)", error.Text);
    }

    [Theory]
    [InlineData("FEATUREID")]
    [InlineData("RESOURCEID")]
    [InlineData("SORTBY")]
    [InlineData("VIEWPARAMS")]
    [InlineData("STOREDQUERY_ID")]
    [InlineData("ALIASES")]
    public async Task The_text_says_that_there_is_no_replacement(string name)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync($"{GetFeature}&{name}=1");

        Assert.EndsWith("There is no replacement.", error.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_option_counts_as_not_sent()
    {
        await using var server = TestServer.Start();
        var empty = string.Concat(_names.Select(name => $"&{name}="));

        // With the part that builds GetFeature this becomes an answer.
        var error = await server.GetErrorAsync($"{GetFeature}{empty}&RESOLVE=");
        Assert.Equal(("OperationNotSupported", "GetFeature"), (error.Code, error.Locator));

        error = await server.GetErrorAsync($"{GetFeature}&RESOLVE=none");
        Assert.Equal(("OperationNotSupported", "GetFeature"), (error.Code, error.Locator));
    }

    [Fact]
    public async Task Only_GetFeature_refuses_them()
    {
        await using var server = TestServer.Start();
        var all = string.Concat(_names.Select(name => $"&{name}=1")) + "&RESOLVE=all";

        await server.GetDocumentAsync(TestServer.GetCapabilities + all);
        var error = await server.GetErrorAsync($"SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType{all}");

        Assert.NotEqual("OptionNotSupported", error.Code);
    }
}
