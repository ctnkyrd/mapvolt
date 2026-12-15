using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.TypeRights;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// 401: no client, and the name is not public, or the WFS has nothing public; or a key that is not valid. 403: a client
/// that the document does not name. Each is an exception report of OWS. That schema needs a code, and of its codes only
/// NoApplicableCode is no wrong hint; it has no locator (OGC 06-121r3, table 25).
/// </summary>
public sealed class TypeRefusalTests
{
    /// <summary>Lakes for one client, the rest for everybody.</summary>
    private static Snapshot Some() =>
        Full().WithClients(Planning, Surveyors).WithAccess("lakes", (Planning, LayerRights.Features));

    /// <summary>Nothing that the WFS could give to everybody, but the WMS has public maps.</summary>
    private static Snapshot NothingPublic() =>
        Some()
            .WithAccess("parcels", (Everybody, LayerRights.Map), (Planning, LayerRights.Features))
            .WithAccess("ponds", (Planning, LayerRights.All))
            .WithAccess("roads", (Surveyors, LayerRights.All))
            .WithAccess("offices", (Everybody, LayerRights.Map)) // for WFS only, so nothing at all
            .WithAccess("notes", (Surveyors, LayerRights.All)); // rivers is for WMS only and stays public

    /// <summary>Every kind of request, also such that cannot be read at all.</summary>
    private static readonly string[] _anything =
    [
        GetCapabilities,
        "REQUEST=GetCapabilities&ACCEPTVERSIONS=1.0.0",
        Describe(),
        Describe("lakes"),
        Describe("parcels"),
        Features("lakes"),
        Features("parcels"),
        Features("nosuch", "&RESULTTYPE=hits"),
        Features("parcels", "&COUNT=x"),
        Features("parcels", "&SORTBY=name"),
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature",
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=Transaction",
        "SERVICE=WMS&REQUEST=GetMap",
        "VERSION=1.1.0&REQUEST=GetFeature&TYPENAME=parcels",
        "REQUEST=GetFeature&TYPENAMES=lakes&TYPENAMES=roads",
        "",
    ];

    /// <summary>The name as it was sent, whether such a layer exists or not.</summary>
    private static void NamesOnly(string name, string text)
    {
        Assert.StartsWith($"TYPENAMES contains '{name}', which is not a public layer of this service.", text);
        Assert.Contains("access key", text);
    }

    /// <summary>The checks of every refusal, GET and HEAD alike, no source read, and no line in the log.</summary>
    private static async Task<string> RefusedAsync(TestServer server, string query, string? client, int status)
    {
        server.Source.Queries.Clear();
        server.Log.Clear();
        var full = await server.TranscriptAsync(query, client);
        Assert.Equal(StartOf(full), await server.TranscriptAsync(query, client, head: true));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/wfs?{query}");
        if (client is not null)
        {
            request.Headers.Add(TestServer.ClientHeader, client);
        }
        using var response = await server.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var error = await TestServer.ReadErrorAsync(response, status, query);
        Assert.Equal((WfsException.NoApplicableCode, null), (error.Code, error.Locator));
        Assert.Empty(server.Source.Queries);
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Level >= LogLevel.Information);
        return error.Text;
    }

    [Theory]
    [InlineData("lakes", "lakes"), InlineData("nosuch", "nosuch"), InlineData("parcels,lakes,nosuch", "lakes")]
    [
        InlineData("nosuch,lakes", "nosuch"),
        InlineData("Lakes,parcels", "Lakes"),
        InlineData("mapvolt:lakes", "mapvolt:lakes")
    ]
    [InlineData("rivers", "rivers"), InlineData("notes", "notes")] // the one for WMS only, and the one without a key
    public async Task A_type_that_is_not_public_needs_a_key(string names, string first)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Some();
        NamesOnly(first, await RefusedAsync(server, Describe(names), null, 401));
        if (!names.Contains(',', StringComparison.Ordinal))
        {
            NamesOnly(first, await RefusedAsync(server, Features(names), null, 401));
            NamesOnly(first, await RefusedAsync(server, Features(names, "&RESULTTYPE=hits"), null, 401));
        }
    }

    /// <summary>The name is asked before everything that stands behind it in the request.</summary>
    [Theory]
    [InlineData("&COUNT=x"), InlineData("&STARTINDEX=-1"), InlineData("&OUTPUTFORMAT=text/plain")]
    [InlineData("&RESULTTYPE=all"), InlineData("&BBOX=1,2"), InlineData("&SRSNAME=EPSG:9")]
    [InlineData("&FILTER=%3Cx"), InlineData("&PROPERTYNAME=nosuch"), InlineData("&BBOX=1,2,3,4&FILTER=%3Cx")]
    public async Task A_name_that_is_not_public_is_refused_before_other_mistakes(string change)
    {
        await using var server = TestServer.Start();
        foreach (var snapshot in new[] { Some(), Some().Without(["lakes"]) })
        {
            server.Snapshots.Current = snapshot;
            NamesOnly("lakes", await RefusedAsync(server, Features("lakes", change), null, 401));
            NamesOnly("nosuch", await RefusedAsync(server, Features("nosuch", change), null, 401));
        }
    }

    /// <summary>What is found before the name is read keeps its status and code, and says nothing about the name.</summary>
    [Theory]
    [InlineData("SERVICE=WMS&REQUEST=GetFeature&TYPENAMES=lakes", "InvalidParameterValue")]
    [InlineData("SERVICE=WFS&VERSION=1.1.0&REQUEST=GetFeature&TYPENAMES=lakes", "InvalidParameterValue")]
    [InlineData("SERVICE=WFS&VERSION=2.0.0&REQUEST=LockFeature&TYPENAMES=lakes", "OperationNotSupported")]
    [InlineData("SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=lakes&SORTBY=name", "OptionNotSupported")]
    [InlineData("SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=lakes&RESOURCEID=1", "OptionNotSupported")]
    [InlineData("SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=lakes,parcels", "OptionNotSupported")]
    public async Task A_mistake_before_the_name_is_reported_first(string query, string code)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Some();
        var error = await server.GetErrorAsync(query);
        Assert.Equal(code, error.Code);
        Assert.DoesNotContain("lakes", error.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// So that a client such as QGIS asks its user for the key as soon as it reads the Capabilities. A public map and a
    /// public layer for WMS only count for the WMS, not for the WFS.
    /// </summary>
    [Fact]
    public async Task If_the_wfs_has_nothing_public_every_request_without_a_client_is_refused()
    {
        await using var server = TestServer.Start();
        foreach (var snapshot in new[] { NothingPublic(), NothingPublic().Without(["lakes", "parcels"]) })
        {
            server.Snapshots.Current = snapshot;
            foreach (var query in _anything)
            {
                Assert.Equal(NothingIsPublic, await RefusedAsync(server, query, null, 401));
            }
            // Who is known gets an answer, also without a right to any type.
            Assert.Equal("200", StatusOf(await server.TranscriptAsync(GetCapabilities, Planning)));
            Assert.Equal("200", StatusOf(await server.TranscriptAsync(GetCapabilities, Surveyors)));
        }
    }

    /// <summary>A public type counts also while it cannot be read: an outage must not ask anybody for a key.</summary>
    [Fact]
    public async Task A_public_type_that_is_away_still_counts()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = NothingPublic()
            .WithAccess("roads", (Everybody, LayerRights.Features))
            .Without(["roads", "lakes"], extentKnown: false);
        Assert.Equal("200", StatusOf(await server.TranscriptAsync(GetCapabilities)));
        Assert.Equal("503", StatusOf(await server.TranscriptAsync(Features("roads"))));
        NamesOnly("lakes", await RefusedAsync(server, Features("lakes"), null, 401));
    }

    /// <summary>Also for what everybody may take, and also if a layer still has an entry for the name.</summary>
    [Theory]
    [InlineData("stranger"), InlineData("PLANNING"), InlineData("planning2"), InlineData("public"), InlineData("")]
    public async Task A_client_that_the_document_does_not_name_is_refused(string client)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Some().WithAccess("roads", ("stranger", LayerRights.All), ("", LayerRights.All));
        foreach (var query in _anything.Append(Features("roads")))
        {
            Assert.Equal(Stranger, await RefusedAsync(server, query, client, 403));
        }
    }

    /// <summary>
    /// The host throws for a key that is not valid. Its text goes out as it is, for every request, also one that cannot
    /// be read and one for a public type. The host is asked once for each request.
    /// </summary>
    [Fact]
    public async Task A_key_that_is_not_valid_is_refused_with_the_text_of_the_host()
    {
        const string Text = "The request has no valid access key. Send one key, never in the address.";
        await using var server = TestServer.Start();
        Assert.True(server.CanNameClients, NoOption);
        var asked = 0;
        server.ClientOf = _ =>
        {
            asked++;
            throw new MapvoltException(ErrorKind.Unauthenticated, Text);
        };
        foreach (var snapshot in new[] { Some(), NothingPublic() })
        {
            server.Snapshots.Current = snapshot;
            foreach (var query in _anything)
            {
                asked = 0;
                Assert.Equal(Text, await RefusedAsync(server, query, null, 401));
                Assert.Equal(3, asked); // RefusedAsync sends three requests
            }
        }
    }

    /// <summary>Without clients no key has a meaning, so a wrong one does no harm either.</summary>
    [Fact]
    public async Task Without_clients_or_without_a_snapshot_the_host_is_not_asked()
    {
        await using var server = TestServer.Start();
        server.Source.Rows = FakeFeatures.Numbered(1);
        var asked = 0;
        server.ClientOf = _ =>
        {
            asked++;
            throw new MapvoltException(ErrorKind.Unauthenticated, "Nobody should read this.");
        };
        server.Snapshots.Current = Full();
        foreach (var query in new[] { GetCapabilities, Describe(), Features("lakes") })
        {
            Assert.Equal("200", StatusOf(await server.TranscriptAsync(query)));
        }
        server.Snapshots.Current = null;
        await server.GetErrorAsync(GetCapabilities, 503);
        await server.GetErrorAsync(Features("lakes"), 503);
        Assert.Equal(0, asked);
    }

    /// <summary>The last round shows that the count works: with the right, the same requests do reach the source.</summary>
    [Fact]
    public async Task A_refused_request_reads_nothing()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Some()
            .WithAccess("lakes", (Planning, LayerRights.Features), (Surveyors, LayerRights.Map));
        string[] reads =
        [
            Features("lakes"),
            Features("mapvolt:lakes", "&RESULTTYPE=hits"),
            Features("lakes", "&COUNT=1&STARTINDEX=2&OUTPUTFORMAT=application/json"),
            Features("lakes", Equal("id", "1")),
        ];
        async Task<int> AskAllAsync(string? client)
        {
            server.Source.Queries.Clear();
            foreach (var query in reads)
            {
                await server.TranscriptAsync(query, client);
                await server.TranscriptAsync(query, client, head: true);
            }
            return server.Source.Queries.Count;
        }
        Assert.Equal(0, await AskAllAsync(null));
        Assert.Equal(0, await AskAllAsync(Surveyors));
        Assert.Equal(0, await AskAllAsync("stranger"));
        Assert.Equal(8, await AskAllAsync(Planning));
    }

    /// <summary>Without the mark the host does not serve a route while clients exist.</summary>
    [Fact]
    public async Task Every_route_of_the_module_has_the_mark()
    {
        await using var server = TestServer.Start();
        Assert.Contains(server.Routes, route => route is RouteEndpoint { RoutePattern.RawText: "/wfs" });
        Assert.All(server.Routes, route => Assert.NotNull(route.Metadata.GetMetadata<AsksRights>()));
    }

    /// <summary>As the WMS has it. Without a value nobody is named, so a host of today still compiles and works.</summary>
    [Fact]
    public void The_host_names_the_client_through_an_option()
    {
        var option = TestServer.ClientOption();
        Assert.True(option is not null, NoOption);
        var options = new WfsOptions { PublicAddress = (_, _) => TestServer.DefaultAddress };
        var client = (Func<HttpContext, string?>)option.GetValue(options)!;
        Assert.Null(client(new DefaultHttpContext()));
    }
}
