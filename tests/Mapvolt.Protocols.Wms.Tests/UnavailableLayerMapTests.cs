using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>GetMap with layers that are offered but cannot be drawn now: the whole map is refused, for a while.</summary>
public sealed class UnavailableLayerMapTests
{
    private static TestServer Start(params string[] unavailable)
    {
        var server = TestServer.Start();
        server.Snapshots.Current = Full().Without(unavailable);
        return server;
    }

    /// <summary>Checks all that a refusal has beside its text, and returns the text.</summary>
    private static async Task<string> RefusalAsync(TestServer server, string query)
    {
        using var response = await server.GetAsync(query);
        var (code, text) = await TestServer.ReadErrorAsync(response, 503); // no-store, length, form of the report
        Assert.Null(code);
        var type = query.Contains("VERSION=1.3.0") ? "text/xml" : "application/vnd.ogc.se_xml";
        Assert.Equal(type, response.Content.Headers.ContentType?.ToString());
        Assert.Equal("5", response.Headers.GetValues("Retry-After").Single());
        Assert.Equal("17", response.Headers.GetValues("Mapvolt-Revision").Single());
        Assert.False(response.Headers.Contains("Mapvolt-Path") || response.Headers.Contains("Server-Timing"));
        Assert.Null(server.Renderer.Last);
        // A client repeats this for every tile, so it must not fill the log.
        Assert.DoesNotContain(server.Log.Lines, line => line.Level >= LogLevel.Warning);
        return text;
    }

    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task One_unavailable_layer_refuses_the_whole_map(string version)
    {
        await using var server = Start("lakes", "ponds", "offices");
        Assert.Equal(
            "Layer lakes cannot be drawn now, so no map was drawn. Source city cannot be read at the moment. "
                + "Try again later, or ask without this layer.",
            await RefusalAsync(server, Map(version, "parcels,lakes"))
        );
        Assert.Equal(
            "Layer ponds cannot be drawn now, so no map was drawn. It does not fit its table any more; "
                + "the operator has to check it. Try again later, or ask without this layer.",
            await RefusalAsync(server, Map(version, "ponds,parcels"))
        );

        using var response = await server.GetAsync(Map(version, "roads,parcels", ",outline"));
        Assert.Equal("image/png", response.Content.Headers.ContentType?.ToString());
        Assert.Equal(["roads", "parcels"], server.Renderer.Last!.Layers.Select(layer => layer.Layer.Definition.Name));
        Assert.Equal(["thin", "outline"], server.Renderer.Last.Layers.Select(layer => layer.Style.Name));
    }

    [Theory]
    [InlineData("lakes", "", "", "lakes")]
    [InlineData("ponds,parcels,lakes", "", "", "ponds")] // the first one of the request, not of the document
    [InlineData("lakes,ponds,lakes", "", "", "lakes")]
    [InlineData("parcels,lakes", "outline,depth", "", "lakes")]
    [InlineData("ponds", "second", "", "ponds")]
    // High-level design, section 3: the other forms of errors are answered as XML.
    [InlineData("parcels,lakes", ",", "EXCEPTIONS=XML", "lakes")]
    [InlineData("parcels,lakes", "", "EXCEPTIONS=INIMAGE", "lakes")]
    [InlineData("parcels,lakes", "", "EXCEPTIONS=BLANK", "lakes")]
    [InlineData("parcels,lakes", "", "EXCEPTIONS=application/vnd.ogc.se_inimage", "lakes")]
    public async Task The_first_unavailable_layer_is_named(string layers, string styles, string change, string first)
    {
        var reason = first == "ponds" ? DoesNotFit : Silent;
        await using var server = Start("lakes", "ponds");
        foreach (var version in Versions)
        {
            var text = await RefusalAsync(server, Map(version, layers, styles, change));
            Assert.StartsWith($"Layer {first} cannot be drawn now, so no map was drawn. {reason} Try again", text);
        }
    }

    /// <summary>The map is at about 1:8,929. The first style has no MaxScaleDenominator, the last one no rule.</summary>
    [Fact]
    public async Task A_layer_that_would_draw_nothing_at_this_scale_refuses_the_map_too()
    {
        await using var server = TestServer.Start();
        var off = Full().Without(["lakes"]);
        foreach (var style in new[] { Samples.Style("a", (100_000, double.PositiveInfinity)), Samples.Style("a") })
        {
            var lakes = off.Unavailable[0] with { Styles = [style] };
            server.Snapshots.Current = off with { Unavailable = [lakes] };
            foreach (var version in Versions)
            {
                Assert.StartsWith("Layer lakes ", await RefusalAsync(server, Map(version, "parcels,lakes")));
            }
        }
    }

    /// <summary>Whoever repeats a request after a 503 must not get a lasting error then.</summary>
    [Theory]
    [InlineData("lakes,nosuch", "", "", "LayerNotDefined", "'nosuch', which is not a layer")]
    [InlineData("lakes,Lakes", "", "", "LayerNotDefined", "'Lakes', which is not a layer")]
    [InlineData("lakes,offices", "", "", "LayerNotDefined", "'offices', which is not a layer")] // only for WFS
    [InlineData("lakes", "nosuch", "", "StyleNotDefined", "'nosuch', but layer lakes")]
    [InlineData("lakes,parcels", "outline,", "", "StyleNotDefined", "'outline', but layer lakes")]
    [InlineData("lakes,parcels", "depth,nosuch", "", "StyleNotDefined", "'nosuch', but layer parcels")]
    [InlineData("lakes,ponds", "depth,depth", "", "StyleNotDefined", "'depth', but layer ponds")]
    [InlineData("lakes,parcels", "depth", "", "InvalidParameterValue", "STYLES has 1 entry")]
    [InlineData("lakes", "", "BBOX=5,0,5,1", "InvalidParameterValue", "no area")]
    [InlineData("lakes", "", "BBOX=0,0,0.000001,1", "InvalidParameterValue", "too small")]
    [InlineData("lakes", "", "BBOX=", "MissingParameterValue", "BBOX")]
    [InlineData("lakes", "", "WIDTH=4097", "InvalidParameterValue", "from 1 to 4096")]
    [InlineData("lakes", "", "{CRS}=EPSG:2320", "Invalid{CRS}", "'EPSG:2320'")]
    [InlineData("lakes", "", "FORMAT=image/jpeg", "InvalidFormat", "'image/jpeg'")]
    [InlineData("lakes", "", "TRANSPARENT=maybe", "InvalidParameterValue", "TRUE or FALSE")]
    [InlineData("lakes", "", "BGCOLOR=red", "InvalidParameterValue", "0xRRGGBB")]
    public async Task Mistakes_come_first(string layers, string styles, string change, string code, string words)
    {
        await using var server = Start("lakes", "ponds", "offices");
        foreach (var (version, crs) in Versions.Zip(["CRS", "SRS"]))
        {
            var (actual, text) = await server.GetErrorAsync(Map(version, layers, styles, change));
            Assert.Equal(code.Replace("{CRS}", crs), actual);
            Assert.Contains(words, text);
            Assert.Null(server.Renderer.Last);
        }
    }

    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task The_reason_is_never_in_a_header_and_head_gives_the_headers_of_get(string version)
    {
        await using var server = TestServer.Start();
        const string Reason = "Kaynak \u0001 <İğdır> & ]]> okunamıyor.";
        server.Snapshots.Current = Full().Without(["lakes"], extentKnown: false, Reason);
        Assert.Contains("<İğdır> & ]]> okunamıyor.", await RefusalAsync(server, Map(version, "lakes")));

        foreach (var query in new[] { Map(version, "lakes"), Capabilities(version) })
        {
            var phrase = query.Contains("GetMap") ? "Service Unavailable" : "OK";
            using var get = await server.GetAsync(query);
            using var message = new HttpRequestMessage(HttpMethod.Head, $"/wms?{query}");
            using var head = await server.Client.SendAsync(message, TestContext.Current.CancellationToken);
            Assert.Equal((phrase, phrase), (get.ReasonPhrase, head.ReasonPhrase));
            Assert.Equal(HeadersOf(get), HeadersOf(head));
            Assert.Contains("Cache-Control: no-store", HeadersOf(head));
            Assert.DoesNotContain(HeadersOf(get), line => line.Contains("Kaynak") || line.Contains("okunam"));
            Assert.Empty(await head.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        }

        // Date and Server-Timing hold times.
        static IEnumerable<string> HeadersOf(HttpResponseMessage response) =>
            response
                .Headers.Concat(response.Content.Headers)
                .Where(header => header.Key is not ("Date" or "Server-Timing"))
                .Select(header => $"{header.Key}: {string.Join(", ", header.Value)}")
                .Order();
    }
}
