using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>How long a client, and a cache on the way to it, may keep an answer.</summary>
public sealed class CapabilitiesCacheControlTests
{
    /// <summary>
    /// With <c>server.public_url</c> everybody gets the same document for a minute. Without it the addresses come from
    /// the request, also from a trusted proxy, and a cache between us and the clients must not keep them.
    /// </summary>
    [Theory]
    [InlineData(null, false, "private, max-age=60")]
    [InlineData("https://maps.example.org", false, "max-age=60")]
    [InlineData(null, true, "no-store")]
    [InlineData("https://maps.example.org", true, "no-store")]
    public async Task Cache_control_follows_the_source_of_the_address(string? publicUrl, bool outage, string expected)
    {
        await using var server = TestServer.Start();
        var settings = Samples.Server(publicUrl: publicUrl, trusted: [System.Net.IPNetwork.Parse("127.0.0.0/8")]);
        server.Snapshots.Current = (outage ? Full().Without(["lakes"]) : Full()) with { Server = settings };
        server.Client.DefaultRequestHeaders.Add("X-Forwarded-Host", "proxy.example");
        foreach (var version in new[] { "1.3.0", "1.1.1", "1.1.0", "1.0.0", "1.1.1&FORMAT=text/xml" })
        {
            foreach (var head in new[] { false, true })
            {
                using var response = await server.AskAsync(Capabilities(version), head: head);
                Assert.Equal(200, (int)response.StatusCode);
                TestServer.AssertCache(expected, response);
            }
        }
    }

    [Theory]
    [InlineData(null), InlineData("https://maps.example.org")]
    public async Task An_error_is_never_kept_and_a_map_has_no_rule(string? publicUrl)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Samples.Snapshot(Samples.Server(publicUrl: publicUrl));
        foreach (var head in new[] { false, true })
        {
            // Status 200 for both. The second one fails after its operation was read as GetCapabilities.
            foreach (var query in new[] { "REQUEST=GetNothing", "REQUEST=GetCapabilities&VERSION=1.3.0&VERSION=1.1.1" })
            {
                using var error = await server.AskAsync(query, head: head);
                Assert.Equal(200, (int)error.StatusCode);
                TestServer.AssertCache("no-store", error);
            }
            using var map = await server.AskAsync(Samples.Map130, head: head);
            TestServer.AssertCache(null, map);
        }
        server.Snapshots.Current = null;
        using var starting = await server.AskAsync(Capabilities("1.3.0"));
        Assert.Equal(503, (int)starting.StatusCode);
        TestServer.AssertCache("no-store", starting);
    }
}
