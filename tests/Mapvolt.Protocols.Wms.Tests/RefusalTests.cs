using System.Runtime.CompilerServices;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wms.Tests.RightsSamples;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// 401: no client, and the name is not public, or the service has nothing public; or a key that is not valid. 403: a
/// client that the document does not name. Each is a report that a WMS client can read, never with status 200.
/// </summary>
public sealed class RefusalTests
{
    private const string Everybody = LayerDefinition.Public;

    private const string NothingIsPublic =
        "This service needs an access key. Send it as the password of HTTP Basic or as a Bearer token.";

    private const string Stranger =
        "The access key is valid, but the active configuration does not name its client. "
        + "Ask the operator of this server.";

    /// <summary>The name as it was sent, whether such a layer exists or not.</summary>
    private static string NotPublic(string name) =>
        $"LAYERS contains '{name}', which is not a public layer of this service. Send an access key as the password of "
        + "HTTP Basic or as a Bearer token, or use the names listed by GetCapabilities; upper and lower case matter.";

    /// <summary>Lakes for one client, the rest for everybody.</summary>
    private static Snapshot Some() =>
        Full().WithClients(Planning, Surveyors).WithAccess("lakes", (Planning, LayerRights.Map));

    /// <summary>Nothing for everybody that WMS could show: one layer gives features only, one is only for WFS.</summary>
    private static Snapshot NothingPublic() =>
        Some()
            .WithAccess("parcels", (Everybody, LayerRights.Features), (Planning, LayerRights.Map))
            .WithAccess("ponds", (Planning, LayerRights.All))
            .WithAccess("roads");

    /// <summary>Every kind of request, also such that cannot be read at all.</summary>
    private static string[] Anything(string version) =>
        [
            Capabilities(version),
            $"REQUEST=capabilities&VERSION={version}",
            Map(version, "lakes"),
            Map(version, "parcels"),
            Map(version, "nosuch"),
            Map(version, "parcels", change: "BBOX=1"),
            $"VERSION={version}&REQUEST=GetNothing",
            $"VERSION={version}",
            $"VERSION={version}&LAYERS=lakes&LAYERS=roads&REQUEST=GetMap",
        ];

    /// <summary>The checks of every error, GET and HEAD alike, no code, the text word for word, and no line in the log.</summary>
    private static async Task RefusedAsync(TestServer server, string query, string? client, int status, string expected)
    {
        server.Renderer.Last = null;
        using var get = await server.AskAsync(query, client: client);
        var (code, text) = await TestServer.ReadErrorAsync(get, status);
        // The standards have no code for it. Another code would be a wrong hint.
        Assert.True(code is null, $"{query}: {code}");
        Assert.Equal(expected, text);

        var full = await server.TranscriptAsync(query, client);
        var head = await server.TranscriptAsync(query, client, head: true);
        Assert.Equal(StartOf(full), head);
        Assert.Null(server.Renderer.Last);
        Assert.DoesNotContain(server.Log.Lines, line =>
            line.Level >= LogLevel.Warning || line.Text.Contains("WMS request", StringComparison.Ordinal)
        );
    }

    /// <summary>EXCEPTIONS has no effect: no form that a client may ask for turns a refusal into a picture.</summary>
    [Theory]
    [InlineData(""), InlineData("XML"), InlineData("INIMAGE"), InlineData("BLANK")]
    [InlineData("application/vnd.ogc.se_xml"), InlineData("application/vnd.ogc.se_inimage")]
    [InlineData("application/vnd.ogc.se_blank")]
    public async Task A_refusal_is_a_report_in_the_form_of_the_version(string exceptions)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Some();
        foreach (var version in Versions)
        {
            foreach (var layers in new[] { "lakes", "nosuch,lakes", "parcels,lakes,nosuch", "Lakes,parcels" })
            {
                var query = Map(version, layers, change: $"EXCEPTIONS={exceptions}");
                // The first name that is not public, in the order of the request.
                var name = layers.Split(',').First(name => name != "parcels");
                await RefusedAsync(server, query, null, 401, NotPublic(name));
                await RefusedAsync(server, query, "stranger", 403, Stranger);
                Assert.Contains($"ServiceExceptionReport version=\"{version}\"", await server.TranscriptAsync(query));
            }
        }
    }

    /// <summary>The name is asked before everything that stands behind it in the request.</summary>
    [Theory]
    [InlineData("{CRS}=EPSG:9"), InlineData("BBOX=1,2"), InlineData("WIDTH=0"), InlineData("FORMAT=image/jpeg")]
    public async Task A_name_that_is_not_public_is_refused_before_other_mistakes(string change)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Some();
        foreach (var version in Versions)
        {
            await RefusedAsync(server, Map(version, "lakes", change: change), null, 401, NotPublic("lakes"));
            await RefusedAsync(server, Map(version, "nosuch", change: change), null, 401, NotPublic("nosuch"));
        }
    }

    /// <summary>What is found before the name is read keeps its status and code, and says nothing about the name.</summary>
    [Theory]
    [InlineData("lakes", "", "VERSION=", "MissingParameterValue")]
    [InlineData("lakes", "default,default", "A=1", "InvalidParameterValue")]
    [InlineData("parcels,lakes", "nosuch,", "A=1", "StyleNotDefined")] // names and their styles one after the other
    public async Task A_mistake_before_the_name_is_reported_first(
        string layers,
        string styles,
        string change,
        string code
    )
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Some();
        foreach (var version in Versions)
        {
            var (actual, text) = await server.GetErrorAsync(Map(version, layers, styles, change));
            Assert.Equal(code, actual);
            Assert.DoesNotContain("lakes", text);
        }
    }

    /// <summary>So that a client such as QGIS asks its user for the key as soon as it reads the Capabilities.</summary>
    [Fact]
    public async Task If_nothing_is_public_every_request_without_a_client_is_refused()
    {
        await using var server = TestServer.Start();
        foreach (var snapshot in new[] { NothingPublic(), NothingPublic().Without(["lakes", "parcels"]) })
        {
            server.Snapshots.Current = snapshot;
            foreach (var query in Versions.SelectMany(Anything).Append("").Append("SERVICE=WFS&REQUEST=GetMap"))
            {
                await RefusedAsync(server, query, null, 401, NothingIsPublic);
            }
            foreach (var version in Versions)
            {
                // Who is known gets an answer, also without a right to any layer.
                Assert.StartsWith("200 ", await server.TranscriptAsync(Capabilities(version), Planning));
                Assert.StartsWith("200 ", await server.TranscriptAsync(Capabilities(version), Surveyors));
            }
        }
    }

    /// <summary>A public layer counts also while it cannot be drawn: an outage must not ask anybody for a key.</summary>
    [Fact]
    public async Task A_public_layer_that_is_lost_still_counts()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = NothingPublic()
            .WithAccess("roads", (Everybody, LayerRights.Map))
            .Without(["roads", "lakes"], extentKnown: false);
        foreach (var version in Versions)
        {
            Assert.StartsWith("200 ", await server.TranscriptAsync(Capabilities(version)));
            Assert.StartsWith("503 ", await server.TranscriptAsync(Map(version, "roads")));
            await RefusedAsync(server, Map(version, "lakes"), null, 401, NotPublic("lakes"));
        }
    }

    /// <summary>Also for what everybody may see, and also if a layer still has an entry for the name.</summary>
    [Theory]
    [InlineData("stranger"), InlineData("PLANNING"), InlineData("planning2"), InlineData("public"), InlineData("")]
    public async Task A_client_that_the_document_does_not_name_is_refused(string client)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Some().WithAccess("roads", ("stranger", LayerRights.All), ("", LayerRights.All));
        foreach (var query in Versions.SelectMany(Anything).Append(Map("1.3.0", "roads")))
        {
            await RefusedAsync(server, query, client, 403, Stranger);
        }
    }

    /// <summary>
    /// The host throws for a key that is not valid. Its text goes out as it is, for every request, also one that cannot
    /// be read and one for a public layer. The host is asked once for each request.
    /// </summary>
    [Fact]
    public async Task A_key_that_is_not_valid_is_refused_with_the_text_of_the_host()
    {
        const string Text = "The request has no valid access key. Send one key, never in the address.";
        await using var server = TestServer.Start();
        var asked = 0;
        server.ClientOf = _ =>
        {
            asked++;
            throw new MapvoltException(ErrorKind.Unauthenticated, Text);
        };
        string[] queries = [.. Versions.SelectMany(Anything), ""];
        foreach (var snapshot in new[] { Some(), NothingPublic() })
        {
            server.Snapshots.Current = snapshot;
            foreach (var query in queries)
            {
                asked = 0;
                await RefusedAsync(server, query, null, 401, Text);
                Assert.Equal(3, asked); // RefusedAsync sends three requests
            }
        }
    }

    /// <summary>Without clients no key has a meaning, so a wrong one does no harm either.</summary>
    [Fact]
    public async Task Without_clients_or_without_a_snapshot_the_host_is_not_asked()
    {
        await using var server = TestServer.Start();
        var asked = 0;
        server.ClientOf = _ =>
        {
            asked++;
            throw new MapvoltException(ErrorKind.Unauthenticated, "Nobody should read this.");
        };
        foreach (var version in Versions)
        {
            server.Snapshots.Current = Full();
            Assert.StartsWith("200 ", await server.TranscriptAsync(Capabilities(version)));
            Assert.StartsWith("200 ", await server.TranscriptAsync(Map(version, "lakes")));
            server.Snapshots.Current = null;
            await server.GetErrorAsync(Capabilities(version), 503);
            await server.GetErrorAsync(Map(version, "lakes"), 503);
        }
        Assert.Equal(0, asked);
    }

    /// <summary>
    /// The real Engine with a source that only counts. The last round shows that the count works: with the right, the
    /// same requests do reach the source.
    /// </summary>
    [Fact]
    public async Task A_refused_request_reads_nothing()
    {
        using var slots = new CpuSlots(2);
        var source = new CountingSource();
        var engine = new MapRenderer(source, new FakeProjection(), null!, null!, new MemoryBudget(1L << 30), slots);
        await using var server = TestServer.Start();
        server.Renderer.Instead = (snapshot, request, ct) => engine.RenderAsync(snapshot, request, ct);
        // In the CRS of the map, because the fake projection cannot change a geometry.
        CompiledLayer Stored(string name) => Samples.Layer(name, FakeProjection.Mercator, null, "default");
        server.Snapshots.Current = Samples
            .Snapshot(null, Stored("lakes"), Stored("parcels"))
            .WithClients(Planning, Surveyors)
            .WithAccess("lakes", (Planning, LayerRights.Map), (Surveyors, LayerRights.Features));

        async Task<int> AskAllAsync(string? client)
        {
            source.Calls = 0;
            foreach (var layers in new[] { "lakes", "parcels,lakes", "lakes,parcels", "lakes,lakes" })
            {
                foreach (var version in Versions)
                {
                    await server.TranscriptAsync(Map(version, layers), client);
                    await server.TranscriptAsync(Map(version, layers), client, head: true);
                }
            }
            return source.Calls;
        }
        Assert.Equal(0, await AskAllAsync(null));
        Assert.Equal(0, await AskAllAsync(Surveyors));
        Assert.Equal(0, await AskAllAsync("stranger"));
        Assert.Equal(16, await AskAllAsync(Planning));
    }

    /// <summary>Without the mark the host does not serve a route while clients exist.</summary>
    [Fact]
    public async Task Every_route_of_the_module_has_the_mark()
    {
        await using var server = TestServer.Start();
        Assert.NotEmpty(server.Routes);
        Assert.All(server.Routes, route => Assert.NotNull(route.Metadata.GetMetadata<AsksRights>()));
        Assert.Contains(server.Routes, route => route is RouteEndpoint { RoutePattern.RawText: "/wms" });
    }

    private sealed class CountingSource : IVectorSources, IVectorSource
    {
        private int _calls;

        public int Calls
        {
            get => _calls;
            set => _calls = value;
        }

        public IVectorSource Get(string name) => this;

        public async IAsyncEnumerable<RawChunk> ReadAsync(
            IReadOnlyList<LayerQuery> queries,
            IMemoryLease memory,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            Interlocked.Increment(ref _calls);
            await Task.Yield();
            throw new MapvoltException(ErrorKind.SourceUnavailable, "It only counts.");
#pragma warning disable CS0162 // makes the method an iterator
            yield break;
#pragma warning restore CS0162
        }

        public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct) => Count<LayerFacts>();

        public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
            Count<DataFingerprint?>();

        public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => throw new NotSupportedException();

        private ValueTask<T> Count<T>()
        {
            Interlocked.Increment(ref _calls);
            throw new NotSupportedException();
        }
    }
}
