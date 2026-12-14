namespace Mapvolt.Protocols.Wfs.Tests;

public sealed class OperationTests
{
    [Theory]
    [InlineData("SERVICE=WFS&REQUEST=GetCapabilities")]
    [InlineData("REQUEST=GetCapabilities")]
    [InlineData("service=wfs&request=getcapabilities")]
    [InlineData("Service=Wfs&ReQuEsT=GETCAPABILITIES")]
    [InlineData("SERVICE=&REQUEST=GetCapabilities")]
    public async Task GetCapabilities_works_in_any_case_and_without_a_service(string query)
    {
        await using var server = TestServer.Start();

        var document = await server.GetDocumentAsync(query);

        // Clients search for this text instead of reading the XML.
        Assert.Contains("<wfs:WFS_Capabilities", document, StringComparison.Ordinal);
    }

    /// <summary>All that OGC 09-025r2 defines and Mapvolt does not have.</summary>
    [Theory]
    [InlineData("GetPropertyValue")]
    [InlineData("ListStoredQueries")]
    [InlineData("DescribeStoredQueries")]
    [InlineData("CreateStoredQuery")]
    [InlineData("DropStoredQuery")]
    [InlineData("LockFeature")]
    [InlineData("GetFeatureWithLock")]
    [InlineData("Transaction")]
    public async Task An_operation_of_the_standard_that_is_missing_is_refused_by_its_name(string operation)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync($"SERVICE=WFS&VERSION=2.0.0&REQUEST={operation}");
        var lower = await server.GetErrorAsync($"SERVICE=WFS&REQUEST={operation.ToLowerInvariant()}");

        Assert.Equal(("OperationNotSupported", operation), (error.Code, error.Locator));
        Assert.Contains("GetCapabilities", error.Text, StringComparison.Ordinal); // what does work
        Assert.Equal("OperationNotSupported", lower.Code);
        Assert.Equal(operation, lower.Locator, ignoreCase: true);
    }

    /// <summary>OGC 09-025r2, 7.5: then the value is wrong, not the operation missing.</summary>
    [Theory]
    [InlineData("GetMap")]
    [InlineData("GetFeatures")]
    [InlineData("İlçe <&\"'>")]
    public async Task A_name_that_no_wfs_has_is_a_wrong_value(string operation)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync($"SERVICE=WFS&VERSION=2.0.0&REQUEST={Uri.EscapeDataString(operation)}");

        Assert.Equal(("InvalidParameterValue", "request"), (error.Code, error.Locator));
        Assert.Contains("GetCapabilities", error.Text, StringComparison.Ordinal);
    }

    /// <summary>Delete each row with the part that builds the operation. A missing version counts as 2.0.0.</summary>
    [Theory]
    [InlineData("GetFeature", "&VERSION=2.0.0")]
    [InlineData("GetFeature", "")]
    public async Task Operations_that_are_not_built_yet_say_so(string operation, string version)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync($"SERVICE=WFS{version}&REQUEST={operation}&TYPENAMES=mapvolt:parcels");

        Assert.Equal(("OperationNotSupported", operation), (error.Code, error.Locator));
    }

    [Theory]
    [InlineData("")]
    [InlineData("SERVICE=WFS")]
    [InlineData("SERVICE=WFS&REQUEST=")]
    public async Task A_missing_operation_is_a_missing_parameter(string query)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync(query);

        Assert.Equal(("MissingParameterValue", "request"), (error.Code, error.Locator));
        Assert.Contains("GetCapabilities", error.Text, StringComparison.Ordinal);
        Assert.Contains("DescribeFeatureType", error.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("WMS")]
    [InlineData("WFS2")]
    public async Task Another_service_is_refused(string service)
    {
        await using var server = TestServer.Start();

        var error = await server.GetErrorAsync($"SERVICE={service}&REQUEST=GetCapabilities");

        Assert.Equal(("InvalidParameterValue", "service"), (error.Code, error.Locator?.ToLowerInvariant()));
        Assert.Contains("WFS", error.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Other_methods_are_not_offered(string method)
    {
        await using var server = TestServer.Start();

        using var response = await server.SendAsync(new HttpMethod(method), TestServer.GetCapabilities);

        Assert.Equal(405, (int)response.StatusCode);
    }

    [Theory]
    [InlineData(TestServer.GetCapabilities, 200)]
    [InlineData("REQUEST=DescribeFeatureType", 200)] // a missing version counts as 2.0.0
    [InlineData(TestServer.DescribeFeatureType + "&TYPENAMES=nothing", 400)]
    [InlineData("REQUEST=GetCapabilities&VERSION=1.1.0", 400)]
    [InlineData("REQUEST=Transaction", 400)]
    public async Task Head_gives_the_headers_of_get_without_a_body(string query, int status)
    {
        await using var server = TestServer.Start();

        using var get = await server.GetAsync(query);
        using var head = await server.SendAsync(HttpMethod.Head, query);

        Assert.Equal((status, status), ((int)get.StatusCode, (int)head.StatusCode));
        Assert.Equal(HeadersOf(get), HeadersOf(head));
        Assert.Contains(HeadersOf(head), line => line.StartsWith("Content-Length: ", StringComparison.Ordinal));
        Assert.Empty(await head.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));

        // Times differ from request to request.
        static string[] HeadersOf(HttpResponseMessage response) =>
            [
                .. response
                    .Headers.Concat(response.Content.Headers)
                    .Where(header => header.Key is not ("Date" or "Server-Timing"))
                    .Select(header => $"{header.Key}: {string.Join(", ", header.Value)}")
                    .Order(StringComparer.Ordinal),
            ];
    }
}
