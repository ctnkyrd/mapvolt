using System.Net;

namespace Mapvolt.Host.Tests;

public sealed class CorsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Exact = """
        version: 1
        server: { cors: ["https://app.example.org", "https://other.example.org:8443"] }
        """;

    private const string Any = """
        version: 1
        server: { cors: ["*"] }
        """;

    private static HttpRequestMessage Get(string path, string? origin, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        return request;
    }

    private static string[] Values(HttpResponseMessage answer, string name) =>
        answer.Headers.TryGetValues(name, out var values) ? [.. values] : [];

    [Theory]
    [InlineData("https://app.example.org")]
    [InlineData("https://other.example.org:8443")]
    public async Task A_configured_origin_gets_exactly_itself_back_and_the_exposed_headers(string origin)
    {
        await using var host = await RunningHost.StartAsync(Exact);

        using var answer = await host.Client.SendAsync(Get("/health/live", origin), Ct);

        Assert.Equal([origin], Values(answer, "Access-Control-Allow-Origin"));
        Assert.Equal(
            ["Server-Timing, Mapvolt-Path, Mapvolt-Revision"],
            Values(answer, "Access-Control-Expose-Headers")
        );
        Assert.Contains("Origin", Values(answer, "Vary"));
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("https://app.example.org.evil.example")]
    [InlineData("http://app.example.org")]
    [InlineData("https://APP.example.org")]
    [InlineData("https://app.example.org/")]
    [InlineData("null")]
    public async Task Any_other_origin_gets_no_permission_but_the_answer_still_varies_by_origin(string origin)
    {
        await using var host = await RunningHost.StartAsync(Exact);

        using var answer = await host.Client.SendAsync(Get("/health/live", origin), Ct);

        Assert.Empty(Values(answer, "Access-Control-Allow-Origin"));
        Assert.Contains("Origin", Values(answer, "Vary"));
    }

    [Fact]
    public async Task A_request_without_origin_varies_by_origin_as_well_so_that_a_cache_cannot_mix_them_up()
    {
        await using var host = await RunningHost.StartAsync(Exact);

        using var answer = await host.Client.SendAsync(Get("/health/live", null), Ct);

        Assert.Empty(Values(answer, "Access-Control-Allow-Origin"));
        Assert.Contains("Origin", Values(answer, "Vary"));
    }

    [Fact]
    public async Task A_star_allows_every_origin_with_a_star_and_needs_no_Vary()
    {
        await using var host = await RunningHost.StartAsync(Any);

        using var answer = await host.Client.SendAsync(Get("/health/live", "https://anything.example"), Ct);

        Assert.Equal(["*"], Values(answer, "Access-Control-Allow-Origin"));
        Assert.Empty(Values(answer, "Vary"));
    }

    /// <summary>
    /// A cache may keep the answer that QGIS got, which sends no origin, and give it to a page. Without the header the
    /// browser would refuse it.
    /// </summary>
    [Theory]
    [InlineData("/health/live")]
    [InlineData("/wms?SERVICE=WMS&REQUEST=GetCapabilities")]
    public async Task With_a_star_an_answer_to_a_request_without_origin_is_good_for_every_page(string path)
    {
        await using var host = await RunningHost.StartAsync(Any);

        using var answer = await host.Client.SendAsync(Get(path, null), Ct);

        Assert.Equal(["*"], Values(answer, "Access-Control-Allow-Origin"));
        Assert.Contains(
            "Mapvolt-Revision",
            Values(answer, "Access-Control-Expose-Headers").SelectMany(v => v.Split(", "))
        );
        Assert.DoesNotContain("Origin", Values(answer, "Vary"));
    }

    [Fact]
    public async Task Without_cors_in_the_document_no_header_is_added()
    {
        await using var host = await RunningHost.StartAsync();

        using var answer = await host.Client.SendAsync(Get("/health/live", "https://app.example.org"), Ct);

        Assert.Empty(Values(answer, "Access-Control-Allow-Origin"));
        Assert.Empty(Values(answer, "Vary"));
    }

    [Fact]
    public async Task A_preflight_from_an_allowed_origin_lists_the_methods_and_repeats_plain_header_names()
    {
        await using var host = await RunningHost.StartAsync(Exact);
        using var request = Get("/wms", "https://app.example.org", HttpMethod.Options);
        request.Headers.Add("Access-Control-Request-Method", "GET");
        request.Headers.Add("Access-Control-Request-Headers", "Content-Type, X-Requested-With");

        using var answer = await host.Client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        Assert.Equal(["https://app.example.org"], Values(answer, "Access-Control-Allow-Origin"));
        Assert.Equal(["GET, HEAD, POST, OPTIONS"], Values(answer, "Access-Control-Allow-Methods"));
        Assert.Equal(["Content-Type, X-Requested-With"], Values(answer, "Access-Control-Allow-Headers"));
        Assert.Contains("Access-Control-Request-Headers", Values(answer, "Vary"));
        Assert.Contains("Origin", Values(answer, "Vary"));
    }

    [Fact]
    public async Task A_preflight_from_another_origin_is_answered_without_permission()
    {
        await using var host = await RunningHost.StartAsync(Exact);
        using var request = Get("/wms", "https://evil.example", HttpMethod.Options);
        request.Headers.Add("Access-Control-Request-Method", "GET");

        using var answer = await host.Client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        Assert.Empty(Values(answer, "Access-Control-Allow-Origin"));
        Assert.Empty(Values(answer, "Access-Control-Allow-Methods"));
    }

    [Theory]
    [InlineData("x\"; evil=1")]
    [InlineData("a<b>")]
    public async Task Requested_headers_that_are_not_plain_names_are_not_repeated(string requested)
    {
        await using var host = await RunningHost.StartAsync(Exact);
        using var request = Get("/wms", "https://app.example.org", HttpMethod.Options);
        request.Headers.Add("Access-Control-Request-Method", "GET");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", requested);

        using var answer = await host.Client.SendAsync(request, Ct);

        Assert.Empty(Values(answer, "Access-Control-Allow-Headers"));
    }

    [Fact]
    public async Task The_map_answer_of_an_allowed_origin_exposes_the_headers_a_page_wants_to_read()
    {
        await using var host = await RunningHost.StartAsync(Exact);

        using var answer = await host.Client.SendAsync(
            Get("/wms?SERVICE=WMS&REQUEST=GetCapabilities", "https://app.example.org"),
            Ct
        );

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(["https://app.example.org"], Values(answer, "Access-Control-Allow-Origin"));
        Assert.Contains(
            "Server-Timing",
            Values(answer, "Access-Control-Expose-Headers").Single(),
            StringComparison.Ordinal
        );
    }
}
