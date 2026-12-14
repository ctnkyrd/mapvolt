using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>What clients may keep, and what the server keeps itself. Alone, because one test looks at the memory.</summary>
[Collection(nameof(Alone))]
public sealed class CacheTests
{
    [CollectionDefinition(nameof(Alone), DisableParallelization = true)]
    public sealed class Alone;

    /// <summary>
    /// The addresses in the document come from the request, so no shared cache may keep it. The order is that of
    /// <see cref="System.Net.Http.Headers.CacheControlHeaderValue"/>, not of the server.
    /// </summary>
    private const string Normal = "max-age=60, private";

    private static async Task<(string? Cache, string? Revision)> HeadersAsync(TestServer server, Snapshot snapshot)
    {
        server.Snapshots.Current = snapshot;
        using var response = await server.GetAsync(TestServer.GetCapabilities);
        Assert.Equal(200, (int)response.StatusCode);
        return (response.Headers.CacheControl?.ToString(), response.Headers.GetValues("Mapvolt-Revision").Single());
    }

    /// <summary>QGIS keeps a document without an expiry date for a day.</summary>
    [Fact]
    public async Task Clients_keep_the_document_for_a_minute_and_not_at_all_during_an_outage()
    {
        await using var server = TestServer.Start();
        foreach (var layer in Offered)
        {
            // There and back, twice: the kept document must not bring the header of the other one.
            Assert.Equal((Normal, "17"), await HeadersAsync(server, Full()));
            Assert.Equal((Normal, "17"), await HeadersAsync(server, Full()));
            Assert.Equal(("no-store", "17"), await HeadersAsync(server, Full().Without([layer])));
            Assert.Equal(("no-store", "17"), await HeadersAsync(server, Full().Without([layer], extentKnown: false)));
        }
    }

    [Fact]
    public async Task A_shared_cache_may_keep_the_document_only_with_a_configured_address()
    {
        await using var server = TestServer.Start();
        var known = Full() with { Server = Server(publicUrl: "https://maps.example.org") };

        Assert.Equal(("max-age=60", "17"), await HeadersAsync(server, known));
        Assert.Equal(("no-store", "17"), await HeadersAsync(server, known.Without(["lakes"])));
        Assert.Equal((Normal, "17"), await HeadersAsync(server, Full()));
    }

    [Fact]
    public async Task An_outage_of_a_layer_for_wms_only_does_not_count()
    {
        await using var server = TestServer.Start();

        Assert.Equal((Normal, "17"), await HeadersAsync(server, Full().Without(["rivers"])));
    }

    /// <summary>The box is simply missing, nothing in the document is wrong.</summary>
    [Fact]
    public async Task An_unknown_extent_of_a_layer_that_can_be_read_does_not_count()
    {
        await using var server = TestServer.Start();

        Assert.Equal((Normal, "17"), await HeadersAsync(server, Snapshot(null, Layer("a"))));
    }

    [Fact]
    public async Task An_error_names_the_revision_too()
    {
        await using var server = TestServer.Start();

        using var response = await server.GetAsync("REQUEST=Transaction");

        await TestServer.ReadErrorAsync(response, 400);
        Assert.Equal(["17"], response.Headers.GetValues("Mapvolt-Revision"));
    }

    /// <summary>The revision stays the same when a layer is lost or comes back. Only the snapshot is another one.</summary>
    [Fact]
    public async Task The_document_follows_the_snapshot_there_and_back()
    {
        await using var server = TestServer.Start();
        var (full, off) = (Full(), Full().Without(["lakes"], extentKnown: false));
        var documents = new List<string>();
        foreach (var snapshot in new[] { full, full, off, full, off, Full() })
        {
            server.Snapshots.Current = snapshot;
            documents.Add(await server.GetDocumentAsync());
        }

        Assert.NotEqual(documents[0], documents[2]);
        Assert.Equal([documents[0], documents[0], documents[2], documents[0], documents[2], documents[0]], documents);
        Assert.Equal((Normal, "18"), await HeadersAsync(server, Full() with { Revision = 18 }));
    }

    [Fact]
    public async Task Clients_at_once_each_get_their_own_address()
    {
        await using var server = TestServer.Start();
        server.PublicAddress = (context, _) => $"http://{context.Request.Host.Value}";

        // The large part of the document is shared, the part with the address never.
        await Parallel.ForAsync(
            0,
            400,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 16,
                CancellationToken = TestContext.Current.CancellationToken,
            },
            async (i, _) =>
            {
                var host = $"host{i % 50}.example";
                var root = SchemaRules.Check(await server.GetDocumentAsync(host: host));
                var addresses = root.Descendants(SchemaRules.OwsNs + "Get")
                    .Select(get => get.Attribute(SchemaRules.XlinkNs + "href")!.Value);
                Assert.All(addresses, address => Assert.Equal($"http://{host}/wfs?", address));
            }
        );
    }

    /// <summary>
    /// A client can invent hosts. The server keeps one document, and nothing per host: the limit is 500 bytes each.
    /// The client reads in small pieces, because large buffers of its own would hide the server. Buffers that earlier
    /// tests left in the shared pool are let go at any moment, and a fall would hide a growth. So there are two rounds,
    /// and the larger growth counts.
    /// </summary>
    [Fact]
    public async Task Invented_hosts_leave_nothing_behind()
    {
        const int Hosts = 2_000;
        await using var server = TestServer.Start();
        server.PublicAddress = (context, _) => $"http://{context.Request.Host.Value}";
        server.Snapshots.Current = Large();
        await AskAsync("warm"); // connections and pools of buffers

        var most = double.MinValue;
        foreach (var round in new[] { "first", "second" })
        {
            server.Snapshots.Current = Large(); // nothing is kept of the round before
            await server.GetDocumentAsync(host: "first.example");
            var before = Held();
            await AskAsync(round);
            most = Math.Max(most, (double)(Held() - before) / Hosts);
        }

        Assert.True(most <= 500, $"{most:0} bytes are kept per host.");

        static Snapshot Large() => Snapshot(null, Layer("long", text: new string('x', 100_000)));

        long Held()
        {
            server.Log.Clear(); // the log of the test holds some KB per request
            return GC.GetTotalMemory(forceFullCollection: true);
        }

        Task AskAsync(string name) =>
            Parallel.ForAsync(
                0,
                Hosts,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 8,
                    CancellationToken = TestContext.Current.CancellationToken,
                },
                async (i, ct) =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"/wfs?{TestServer.GetCapabilities}");
                    request.Headers.Host = $"{name}{i}.example";
                    const HttpCompletionOption Streamed = HttpCompletionOption.ResponseHeadersRead;
                    using var response = await server.Client.SendAsync(request, Streamed, ct);
                    await using var body = await response.Content.ReadAsStreamAsync(ct);
                    var piece = new byte[4096];
                    while (await body.ReadAsync(piece, ct) > 0) { }
                }
            );
    }

    /// <summary>Kestrel lets no line break through, but the log must not depend on it.</summary>
    [Fact]
    public async Task An_address_never_writes_a_line_into_the_log()
    {
        await using var server = TestServer.Start();
        server.PublicAddress = (_, _) => "http://a.example\r\nforged line\n<&\"";

        SchemaRules.Check(await server.GetDocumentAsync());
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of the request");

        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Text.Contains("\nforged", StringComparison.Ordinal));
    }
}
