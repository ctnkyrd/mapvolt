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
    [InlineData("VIEWPARAMS")]
    [InlineData("STOREDQUERY_ID")]
    [InlineData("ALIASES")]
    public async Task The_text_says_that_there_is_no_replacement(string name)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync($"{GetFeature}&{name}=1");

        Assert.EndsWith("There is no replacement.", error.Text, StringComparison.Ordinal);
    }

    /// <summary>Test 29: the requests of OWSLib 0.36.0 and of ogr2ogr -sql with ORDER BY, as recorded.</summary>
    [Theory]
    [InlineData(
        "service=WFS&version=2.0.0&request=GetFeature&query=%3Cfes%3AFilter+xmlns%3Afes%3D%22http%3A%2F%2Fwww.opengis.net%2Ffes%2F2.0%22%3E%3Cfes%3APropertyIsEqualTo%3E%3Cfes%3AValueReference%3Ekind%3C%2Ffes%3AValueReference%3E%3Cfes%3ALiteral%3Ekonut%3C%2Ffes%3ALiteral%3E%3C%2Ffes%3APropertyIsEqualTo%3E%3C%2Ffes%3AFilter%3E&typenames=mapvolt%3Aparcels",
        "query",
        "QUERY is not supported. Send the filter as FILTER; OWSLib sends it as QUERY with GET."
    )]
    [InlineData(
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels&STARTINDEX=0&COUNT=5&SORTBY=ad",
        "SORTBY",
        "SORTBY is not supported. Sort after reading; for ogr2ogr -sql with ORDER BY, add -dialect OGRSQL."
    )]
    public async Task Recorded_clients_learn_what_to_do_instead(string query, string locator, string text)
    {
        await using var server = TestServer.Start();

        Assert.Equal(new OwsError("OptionNotSupported", locator, text), await server.GetErrorAsync(query));
    }

    [Fact]
    public async Task An_empty_option_counts_as_not_sent()
    {
        await using var server = TestServer.Start();
        var empty = string.Concat(_names.Select(name => $"&{name}="));

        using var empties = await server.GetAsync($"{GetFeature}{empty}&RESOLVE=");
        using var none = await server.GetAsync($"{GetFeature}&RESOLVE=none");

        Assert.Equal((200, 200), ((int)empties.StatusCode, (int)none.StatusCode));
    }

    [Fact]
    public async Task Only_GetFeature_refuses_them()
    {
        await using var server = TestServer.Start();
        var all = string.Concat(_names.Select(name => $"&{name}=1")) + "&RESOLVE=all";

        await server.GetDocumentAsync(TestServer.GetCapabilities + all);
        Assert.Equal(await server.GetSchemaAsync(), await server.GetSchemaAsync(all));
    }
}
