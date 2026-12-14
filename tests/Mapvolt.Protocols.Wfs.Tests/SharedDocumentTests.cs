using System.Globalization;
using System.Net.Sockets;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// All clients get the same bytes after the start of the document. What one of them does must not reach the others, and
/// none of them may cost a copy. Alone, because one test looks at the memory.
/// </summary>
[Collection(nameof(CacheTests.Alone))]
public sealed class SharedDocumentTests(ITestOutputHelper output)
{
    /// <summary>Nobody is disconnected while a test looks.</summary>
    private static readonly SlowClientRule _patient = new(1, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>4 MB, so that most of it is still on the server while the client does not read.</summary>
    private static Snapshot Large(string title) =>
        Snapshot(Server(title: title), Layer("parcels", title: title, text: new string(title[0], 4_000_000)));

    /// <summary>A client can invent a host for each connection and then not read. See also CacheTests.</summary>
    [Fact]
    public async Task Fifty_clients_with_fifty_hosts_that_do_not_read_share_one_document()
    {
        const int Clients = 50;
        await using var server = TestServer.Start(_patient);
        server.PublicAddress = (context, _) => $"http://{context.Request.Host.Value}";
        server.Snapshots.Current = Large("before");
        var document = (await server.GetDocumentAsync()).Length;
        var before = Held();
        var clients = new List<Socket>();
        try
        {
            for (var i = 0; i < Clients; i++)
            {
                clients.Add(await SlowClientTests.AskAsync(server, $"host{i}.example"));
            }
            // The first byte of each answer: from here on the server has all that it will hold for this client.
            foreach (var client in clients)
            {
                var first = client.ReceiveAsync(new byte[1], Ct).AsTask();
                Assert.Equal(1, await first.WaitAsync(TimeSpan.FromSeconds(30), Ct));
            }

            var growth = (double)(Held() - before) / document;

            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{growth:0.00} documents of {document}"));
            Assert.True(growth <= 5, $"{growth:0.00} documents are held."); // a fall comes from earlier tests
            Assert.Equal(1, server.Finished); // all are still waiting, or the test says nothing
        }
        finally
        {
            clients.ForEach(client => client.Dispose());
        }

        long Held()
        {
            server.Log.Clear(); // the log of the test holds some KB per request
            return GC.GetTotalMemory(forceFullCollection: true);
        }
    }

    [Fact]
    public async Task A_client_that_reads_over_a_change_gets_the_document_that_it_began()
    {
        await using var server = TestServer.Start(_patient);
        server.Snapshots.Current = Large("before");
        var expected = await server.Client.GetByteArrayAsync($"/wfs?{TestServer.GetCapabilities}", Ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/wfs?{TestServer.GetCapabilities}");
        using var slow = await server.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        await using var body = await slow.Content.ReadAsStreamAsync(Ct);
        using var got = new MemoryStream();
        got.WriteByte((byte)body.ReadByte());

        server.Snapshots.Current = Large("afterwards").Without(["parcels"]);
        Assert.DoesNotContain("before", await server.GetDocumentAsync(), StringComparison.Ordinal);
        GC.Collect(); // nothing but this answer holds the old document now
        await body.CopyToAsync(got, Ct);

        Assert.Equal(expected.Length, slow.Content.Headers.ContentLength);
        Assert.True(expected.AsSpan().SequenceEqual(got.ToArray()), "The bytes differ.");
    }

    /// <summary>
    /// The host is asked for the address between the choice of the snapshot and the first byte. The titles stand on both
    /// sides of the cut: that of the server in the start, that of the layer in the shared part.
    /// </summary>
    [Fact]
    public async Task A_change_during_a_request_does_not_mix_two_documents()
    {
        await using var server = TestServer.Start();
        var calm = Snapshot(Server(title: "calm"), Layer("a", title: "calm"));
        var outage = Snapshot(Server(title: "outage", publicUrl: "https://a.example"), Layer("a", title: "outage"))
            .Without(["a"]);
        foreach (
            var (now, next, title, cache) in new[]
            {
                (calm, outage with { Revision = 18 }, "calm", "max-age=60, private"),
                (outage, calm with { Revision = 18 }, "outage", "no-store"),
            }
        )
        {
            server.Snapshots.Current = now;
            server.PublicAddress = (_, _) =>
            {
                server.Snapshots.Current = next;
                return TestServer.DefaultAddress;
            };

            using var response = await server.GetAsync(TestServer.GetCapabilities);

            var root = SchemaRules.Check(await response.Content.ReadAsStringAsync(Ct));
            var titles = root.Descendants().Where(element => element.Name.LocalName == "Title");
            Assert.Equal([title, title], titles.Select(element => element.Value));
            Assert.Equal(cache, response.Headers.CacheControl?.ToString());
            Assert.Equal(["17"], response.Headers.GetValues("Mapvolt-Revision"));
        }
    }

    [Fact]
    public async Task Clients_that_leave_in_the_middle_spoil_nothing_and_are_no_error()
    {
        const int Clients = 20;
        await using var server = TestServer.Start(_patient);
        server.Snapshots.Current = Large("before");
        var expected = await server.GetDocumentAsync();
        for (var i = 0; i < Clients; i++)
        {
            using var client = await SlowClientTests.AskAsync(server);
            Assert.Equal(1, await client.ReceiveAsync(new byte[1], Ct));
        }
        await TestServer.UntilAsync(() => server.Finished == Clients + 1, "the end of the clients that left");

        Assert.True(expected == await server.GetDocumentAsync(), "The documents differ.");
        Assert.DoesNotContain(server.Log.Lines, line => line.Level >= LogLevel.Warning);
    }
}
