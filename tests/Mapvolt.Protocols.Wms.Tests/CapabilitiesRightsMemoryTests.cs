using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Engine;
using static Mapvolt.Protocols.Wms.Tests.RightsSamples;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// 200 clients, of which no two see the same of 5,000 layers, under invented hosts. The shared document stays one
/// document: nothing is kept per client or per host. The limits are those of <see cref="CapabilitiesMemoryTests"/>.
/// </summary>
[Collection(nameof(AloneInTheProcess))]
public sealed class CapabilitiesRightsMemoryTests(ITestOutputHelper output)
{
    private const int Clients = 200;
    private const int Layers = 5_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Everybody sees all layers but the first 200. Of those each client sees all but the one of its number.</summary>
    private static Snapshot Large(int characters)
    {
        string[] clients = [.. Enumerable.Range(0, Clients).Select(i => $"client{i}")];
        var everybody = Access((LayerDefinition.Public, LayerRights.Map));
        var text = new string('x', characters);
        CompiledLayer Layer(int number)
        {
            var layer = Samples.Layer($"layer{number}", FakeProjection.Wgs84, new Box(26, 36, 45, 42), "default");
            var access =
                number >= Clients
                    ? everybody
                    : Access([.. clients.Where((_, i) => i != number).Select(name => (name, LayerRights.Map))]);
            return layer with { Definition = layer.Definition with { Abstract = text, Access = access } };
        }
        return Samples.Snapshot(null, [.. Enumerable.Range(0, Layers).Select(Layer)]).WithClients(clients);
    }

    /// <summary>The length of a document, after a look at who sees what.</summary>
    private static async Task<long> LengthAsync(TestServer server, string version)
    {
        using var response = await AskAsync(server, HttpMethod.Get, version, "first.example", "client0");
        // Not with the methods of HttpContent: they leave buffers of this size in the shared pool. These are let go
        // at any moment, and the fall would hide a growth.
        var bytes = new byte[response.Content.Headers.ContentLength!.Value];
        await using var body = await response.Content.ReadAsStreamAsync(Ct);
        await body.ReadExactlyAsync(bytes, Ct);
        Assert.Equal(-1, bytes.AsSpan().IndexOf("<Name>layer0</Name>"u8));
        Assert.NotEqual(-1, bytes.AsSpan().IndexOf("<Name>layer1</Name>"u8));
        Assert.NotEqual(-1, bytes.AsSpan().IndexOf("<Name>layer4999</Name>"u8));
        return bytes.Length;
    }

    private static async Task<HttpResponseMessage> AskAsync(
        TestServer server,
        HttpMethod method,
        string version,
        string host,
        string client
    )
    {
        using var request = new HttpRequestMessage(method, $"/wms?{Capabilities(version)}");
        request.Headers.Host = host;
        request.Headers.Add(TestServer.ClientHeader, client);
        return await server.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
    }

    private static async Task<long> HeldAsync(TestServer server)
    {
        // The last answer is still held by its connection and by the stack. A small one takes its place.
        using (await AskAsync(server, HttpMethod.Head, "1.3.0", "first.example", "client0")) { }
        server.Log.Clear(); // the log of the test holds some KB per request
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private void Write(FormattableString line) => output.WriteLine(line.ToString(CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task Two_hundred_clients_that_do_not_read_share_one_document(string version)
    {
        // Nobody is disconnected while the test looks.
        var patient = new SlowClientRule(1, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));
        await using var server = TestServer.Start(slowClients: patient);
        server.Snapshots.Current = Large(1_000); // so that a document stands out from the buffers of connections
        var document = await LengthAsync(server, version);
        var before = await HeldAsync(server);
        var clients = new List<Socket>();
        try
        {
            for (var i = 0; i < Clients; i++)
            {
                var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                clients.Add(client);
                client.ReceiveBufferSize = 8 * 1024;
                await client.ConnectAsync(server.Address.Host, server.Address.Port, Ct);
                var request =
                    $"GET /wms?{Capabilities(version)} HTTP/1.1\r\nHost: host{i}.example\r\n"
                    + $"{TestServer.ClientHeader}: client{i}\r\n\r\n";
                await client.SendAsync(Encoding.ASCII.GetBytes(request), Ct);
            }
            // The first byte of each answer: from here on the server has all that it will hold for this client.
            foreach (var client in clients)
            {
                var first = client.ReceiveAsync(new byte[1], Ct).AsTask();
                Assert.Equal(1, await first.WaitAsync(TimeSpan.FromSeconds(30), Ct));
            }

            var growth = (double)(await HeldAsync(server) - before) / document;
            Write($"{Clients} clients that do not read: {growth:0.00} documents of {document:N0} bytes");
            Assert.True(growth <= 5, $"{growth:0.00} documents are held.");
        }
        finally
        {
            clients.ForEach(client => client.Dispose());
        }
    }

    /// <summary>Two rounds, and the larger growth counts, because a fall of earlier buffers would hide a growth.</summary>
    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task Two_hundred_clients_with_twenty_hosts_each_leave_nothing_behind(string version)
    {
        const int Hosts = 20;
        await using var server = TestServer.Start();
        server.Snapshots.Current = Large(0);
        await AskAllAsync("warm", hosts: 2); // connections and pools of buffers

        var most = double.MinValue;
        foreach (var round in new[] { "first", "second" })
        {
            server.Snapshots.Current = Large(0); // nothing is kept of the round before
            await LengthAsync(server, version);
            var before = await HeldAsync(server);
            await AskAllAsync(round);
            most = Math.Max(most, (double)(await HeldAsync(server) - before) / (Clients * Hosts));
            Write($"{round} round: at most {most:0} bytes for each client and host");
        }
        Assert.True(most <= 500, $"{most:0} bytes are kept for each client and host.");

        // One whole document for each client, then only the length, which needs the same knowledge of the rights.
        Task AskAllAsync(string name, int hosts = Hosts) =>
            Parallel.ForEachAsync(
                Enumerable.Range(0, Clients * hosts),
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct },
                async (i, ct) =>
                {
                    var method = i < Clients ? HttpMethod.Get : HttpMethod.Head;
                    using var response = await AskAsync(
                        server,
                        method,
                        version,
                        $"{name}{i}.example",
                        $"client{i % Clients}"
                    );
                    Assert.Equal(200, (int)response.StatusCode);
                    await using var body = await response.Content.ReadAsStreamAsync(ct);
                    var piece = new byte[4096]; // large buffers of the client would hide the server
                    while (await body.ReadAsync(piece, ct) > 0) { }
                }
            );
    }

    /// <summary>The host is asked for the picture side when the content is worked out, and only then.</summary>
    [Fact]
    public async Task The_content_is_worked_out_once_for_all_clients()
    {
        await using var server = TestServer.Start();
        var built = 0;
        server.PictureSide = () =>
        {
            Interlocked.Increment(ref built);
            Thread.Sleep(200); // the first requests come together
            return 4096;
        };
        for (var snapshot = 1; snapshot <= 2; snapshot++)
        {
            server.Snapshots.Current = Large(0);
            await Parallel.ForEachAsync(
                Enumerable.Range(0, 64),
                new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Ct },
                async (i, _) =>
                {
                    var text = await server.TranscriptAsync(Capabilities(Versions[i % 2]), $"client{i}");
                    Assert.DoesNotContain($"<Name>layer{i}</Name>", text);
                    Assert.Contains($"<Name>layer{i + 1}</Name>", text);
                }
            );
            Assert.Equal(snapshot, built);
        }
    }
}
