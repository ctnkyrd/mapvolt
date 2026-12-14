using System.Net;
using System.Xml.Linq;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>Section 1.2: public_url, then a trusted proxy, then the request. The tests connect from 127.0.0.1.</summary>
public sealed class PublicAddressTests
{
    private static readonly IPNetwork _loopback = IPNetwork.Parse("127.0.0.0/8");
    private static readonly IPNetwork _elsewhere = IPNetwork.Parse("10.0.0.0/8");

    private static async Task<string> AddressAsync(TestServer server, params (string Name, string Value)[] headers)
    {
        var lines = headers.Any(h => h.Name == "Host") ? headers : [("Host", "direct.example:81"), .. headers];
        var answer = await server.SendRawAsync(
            "GET /wms?REQUEST=GetCapabilities HTTP/1.1\r\nConnection: close\r\n"
                + string.Concat(lines.Select(h => $"{h.Name}: {h.Value}\r\n"))
                + "\r\n"
        );
        Assert.StartsWith("HTTP/1.1 200", answer, StringComparison.Ordinal);
        var document = XDocument.Parse(answer[answer.IndexOf("<?xml", StringComparison.Ordinal)..]);
        var addresses = document
            .Descendants(XName.Get("OnlineResource", "http://www.opengis.net/wms"))
            .Select(e => e.Attribute(XName.Get("href", "http://www.w3.org/1999/xlink"))!.Value)
            .ToArray();
        Assert.Equal(3, addresses.Length);
        Assert.Equal(addresses[1], addresses[2]);
        Assert.Equal(addresses[0] + "wms?", addresses[1]);
        return addresses[0];
    }

    private static (string, string)[] Forwarded(string proto, string host, string prefix) =>
        [("X-Forwarded-Proto", proto), ("X-Forwarded-Host", host), ("X-Forwarded-Prefix", prefix)];

    [Theory]
    [InlineData("https://maps.example.org/gis", "https://maps.example.org/gis/")]
    [InlineData("https://maps.example.org/gis/", "https://maps.example.org/gis/")]
    [InlineData("https://maps.example.org:8443", "https://maps.example.org:8443/")]
    [InlineData("https://maps.example.org/a&b?x=1#y", "https://maps.example.org/a&b/")]
    public async Task The_configured_address_wins_over_everything(string configured, string expected)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Samples.Snapshot(Samples.Server(publicUrl: configured, trusted: [_loopback]));

        Assert.Equal(expected, await AddressAsync(server, Forwarded("https", "proxy.example", "/p")));
    }

    [Fact]
    public async Task A_trusted_proxy_is_believed()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Samples.Snapshot(Samples.Server(trusted: [_elsewhere, _loopback]));

        Assert.Equal(
            "https://maps.example.org:8443/gis/",
            await AddressAsync(server, Forwarded("HTTPS", "maps.example.org:8443", "/gis/"))
        );
        // Each header counts by itself.
        Assert.Equal("https://direct.example:81/", await AddressAsync(server, ("X-Forwarded-Proto", "https")));
        Assert.Equal("http://direct.example:81/gis/", await AddressAsync(server, ("X-Forwarded-Prefix", "/gis")));
    }

    [Fact]
    public async Task Of_several_values_only_the_one_of_the_proxy_counts()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Samples.Snapshot(Samples.Server(trusted: [_loopback]));

        // The client sent the first value, the proxy added the second one behind it.
        Assert.Equal(
            "https://maps.example.org/",
            await AddressAsync(
                server,
                ("X-Forwarded-Proto", "http, https"),
                ("X-Forwarded-Host", "evil.example"),
                ("X-Forwarded-Host", "maps.example.org")
            )
        );
    }

    [Fact]
    public async Task Headers_of_anybody_else_are_ignored()
    {
        await using var server = TestServer.Start();
        foreach (var trusted in new IPNetwork[][] { [], [_elsewhere] })
        {
            server.Snapshots.Current = Samples.Snapshot(Samples.Server(trusted: [.. trusted]));

            Assert.Equal(
                "http://direct.example:81/",
                await AddressAsync(server, Forwarded("https", "evil.example", "/evil"))
            );
        }
    }

    [Theory]
    [InlineData("javascript", "a\"><x>", "/\"><x>")]
    [InlineData("", "", "")]
    [InlineData("ftp", "user@evil.example", "no-slash")]
    [InlineData("https://x", "evil.example/path", "/a b")]
    [InlineData("http s", "a b", "/a?b=c")]
    [InlineData("1", "a:b:c", "/a;b")]
    public async Task A_forwarded_value_that_is_no_address_is_passed_over(string proto, string host, string prefix)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Samples.Snapshot(Samples.Server(trusted: [_loopback]));

        Assert.Equal("http://direct.example:81/", await AddressAsync(server, Forwarded(proto, host, prefix)));
    }

    [Theory]
    [InlineData("a&b'c")]
    [InlineData("$(x)")]
    public async Task A_forged_host_that_kestrel_lets_through_is_replaced(string host)
    {
        await using var server = TestServer.Start();

        Assert.Equal(server.Address.ToString(), await AddressAsync(server, ("Host", host)));
    }

    [Theory]
    [InlineData("a\"><x>")]
    [InlineData("<script>")]
    [InlineData("a;b=c")]
    [InlineData("user@evil.example")]
    public async Task A_host_that_is_no_host_is_refused_by_kestrel(string host)
    {
        await using var server = TestServer.Start();

        var answer = await server.SendRawAsync(
            $"GET /wms?REQUEST=GetCapabilities HTTP/1.1\r\nConnection: close\r\nHost: {host}\r\n\r\n"
        );

        Assert.StartsWith("HTTP/1.1 400", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_request_without_a_host_gets_the_address_of_the_server()
    {
        await using var server = TestServer.Start();

        var answer = await server.SendRawAsync("GET /wms?REQUEST=GetCapabilities HTTP/1.0\r\n\r\n");

        Assert.Contains($"xlink:href=\"{server.Address}wms?\"", answer, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[::1]:8080", "http://[::1]:8080/")]
    [InlineData("my_service:8080", "http://my_service:8080/")]
    public async Task Other_forms_of_a_host_are_kept(string host, string expected)
    {
        await using var server = TestServer.Start();

        Assert.Equal(expected, await AddressAsync(server, ("Host", host)));
    }
}
