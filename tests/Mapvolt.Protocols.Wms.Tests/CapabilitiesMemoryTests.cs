using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Engine;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>Runs alone, because it looks at the memory of the whole process.</summary>
[CollectionDefinition(nameof(AloneInTheProcess), DisableParallelization = true)]
public sealed class AloneInTheProcess;

/// <summary>
/// Without <c>server.public_url</c> a client can invent any number of addresses with its Host header. None of them may
/// cost a copy of the document.
/// </summary>
[Collection(nameof(AloneInTheProcess))]
public sealed class CapabilitiesMemoryTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The abstracts make the document large, so that it stands out from buffers of connections.</summary>
    private static Snapshot Large(int layers)
    {
        CompiledLayer Layer(int number)
        {
            var layer = Samples.Layer($"layer{number}", FakeProjection.Wgs84, new Box(26, 36, 45, 42), "default");
            return layer with { Definition = layer.Definition with { Abstract = new string('x', 4_000) } };
        }
        return Samples.Snapshot(null, [.. Enumerable.Range(0, layers).Select(Layer)]);
    }

    private static long Held(TestServer server)
    {
        server.Log.Clear(); // the log of the test holds some KB per request
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    /// <summary>What is held now beside what was held before, in documents.</summary>
    private double Growth(TestServer server, long before, long document, string what)
    {
        var growth = (double)(Held(server) - before) / document;
        output.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"{what}: {growth:0.00} documents of {document:N0} bytes")
        );
        return growth;
    }

    private static async Task<long> LengthAsync(TestServer server, string version)
    {
        using var response = await server.AskAsync(Capabilities(version), "first.example");
        return (await response.Content.ReadAsByteArrayAsync(Ct)).Length;
    }

    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task Fifty_clients_with_fifty_hosts_that_do_not_read_share_one_document(string version)
    {
        const int Clients = 50;
        // Nobody is disconnected while the test looks.
        var patient = new SlowClientRule(1, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));
        await using var server = TestServer.Start(slowClients: patient);
        server.Snapshots.Current = Large(1_000);
        var document = await LengthAsync(server, version);
        var before = Held(server);
        var clients = new List<Socket>();
        try
        {
            for (var i = 0; i < Clients; i++)
            {
                var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                clients.Add(client);
                client.ReceiveBufferSize = 8 * 1024;
                await client.ConnectAsync(server.Address.Host, server.Address.Port, Ct);
                var request = $"GET /wms?{Capabilities(version)} HTTP/1.1\r\nHost: host{i}.example\r\n\r\n";
                await client.SendAsync(Encoding.ASCII.GetBytes(request), Ct);
            }
            // The first byte of each answer: from here on the server has all that it will hold for this client.
            foreach (var client in clients)
            {
                Assert.Equal(
                    1,
                    await client.ReceiveAsync(new byte[1], Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct)
                );
            }

            var growth = Growth(server, before, document, $"{Clients} clients that do not read");

            Assert.True(growth <= 5, $"{growth:0.00} documents are held."); // a fall comes from earlier tests
        }
        finally
        {
            clients.ForEach(client => client.Dispose());
        }
    }

    /// <summary>
    /// The small things count too: what is kept for an address may be less than a document. So the limit is 500 bytes
    /// per host. The client reads in small pieces, because large buffers of its own would hide the server. Buffers that
    /// earlier tests left in the shared pool are let go at any moment, and a fall would hide a growth. So there are two
    /// rounds, and the larger growth counts.
    /// </summary>
    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task Four_thousand_hosts_leave_nothing_behind(string version)
    {
        const int Hosts = 4_000;
        await using var server = TestServer.Start();
        server.Snapshots.Current = Large(50);
        await AskAllAsync("warm"); // connections and pools of buffers

        var most = double.MinValue;
        foreach (var round in new[] { "first", "second" })
        {
            server.Snapshots.Current = Large(50); // nothing is kept of the round before
            var document = await LengthAsync(server, version);
            var before = Held(server);
            await AskAllAsync(round);
            most = Math.Max(most, Growth(server, before, document, $"{Hosts} hosts, {round} round") * document / Hosts);
        }
        Assert.True(most <= 500, $"{most:0} bytes are kept per host.");

        Task AskAllAsync(string name) =>
            Parallel.ForEachAsync(
                Enumerable.Range(0, Hosts),
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct },
                async (i, ct) =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"/wms?{Capabilities(version)}");
                    request.Headers.Host = $"{name}{i}.example";
                    const HttpCompletionOption Streamed = HttpCompletionOption.ResponseHeadersRead;
                    using var response = await server.Client.SendAsync(request, Streamed, ct);
                    await using var body = await response.Content.ReadAsStreamAsync(ct);
                    var piece = new byte[4096];
                    while (await body.ReadAsync(piece, ct) > 0) { }
                }
            );
    }

    /// <summary>
    /// The host is asked for the picture side when the content is worked out, and only then. The first requests come
    /// together, while that is still going on.
    /// </summary>
    [Fact]
    public async Task The_content_is_worked_out_once_for_all_hosts_and_both_versions()
    {
        await using var server = TestServer.Start();
        var built = 0;
        server.PictureSide = () =>
        {
            Interlocked.Increment(ref built);
            Thread.Sleep(200);
            return 4096;
        };
        for (var snapshot = 1; snapshot <= 2; snapshot++)
        {
            server.Snapshots.Current = Large(1);
            await AskManyAsync(server, 64);
            Assert.Equal(snapshot, built);
        }
    }

    private static Task AskManyAsync(TestServer server, int hosts) =>
        Parallel.ForEachAsync(
            Enumerable.Range(0, hosts),
            new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Ct },
            async (i, _) =>
            {
                using var response = await server.AskAsync(Capabilities(Versions[i % 2]), $"host{i}.example");
                var text = await response.Content.ReadAsStringAsync(Ct);
                Assert.Equal(3, text.Split($"=\"http://host{i}.example/").Length - 1); // each address, and no other
                Assert.EndsWith("_Capabilities>", text, StringComparison.Ordinal);
            }
        );
}
