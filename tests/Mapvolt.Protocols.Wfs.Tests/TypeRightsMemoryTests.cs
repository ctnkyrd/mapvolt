using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Engine;
using static Mapvolt.Protocols.Wfs.Tests.TypeRights;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Clients with different rights still share the bytes of the types that they may all take: nothing is kept per
/// client, per set of rights or per address. The limit is that of <see cref="SharedDocumentTests"/>. Alone, because it
/// looks at the memory.
/// </summary>
[Collection(nameof(CacheTests.Alone))]
public sealed class TypeRightsMemoryTests(ITestOutputHelper output)
{
    private const int Clients = 50;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Fifty_clients_with_their_own_rights_and_hosts_that_do_not_read_share_one_document()
    {
        // 4 MB that everybody may take, and for each client a type of its own.
        string[] clients = [.. Enumerable.Range(0, Clients).Select(i => $"client{i}")];
        var own = Enumerable.Range(0, Clients).Select(i => Samples.Layer($"own{i}"));
        var snapshot = Samples
            .Snapshot(null, [Samples.Layer("parcels", text: new string('p', 4_000_000)), .. own])
            .WithClients(clients);
        for (var i = 0; i < Clients; i++)
        {
            snapshot = snapshot.WithAccess($"own{i}", (clients[i], LayerRights.Features));
        }
        await using var server = TestServer.Start(
            new SlowClientRule(1, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10))
        );
        Assert.True(server.CanNameClients, NoOption);
        server.PublicAddress = (context, _) => $"http://{context.Request.Host.Value}";
        server.Snapshots.Current = snapshot;
        var document = await server.TranscriptAsync(GetCapabilities, clients[0]);
        Assert.Contains(">mapvolt:own0<", document);
        Assert.DoesNotContain(">mapvolt:own1<", document);
        var before = Held();
        var sockets = new List<Socket>();
        try
        {
            for (var i = 0; i < Clients; i++)
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                sockets.Add(socket);
                socket.ReceiveBufferSize = 8 * 1024;
                await socket.ConnectAsync(server.Address.Host, server.Address.Port, Ct);
                var request =
                    $"GET /wfs?{GetCapabilities} HTTP/1.1\r\nHost: host{i}.example\r\n"
                    + $"{TestServer.ClientHeader}: {clients[i]}\r\n\r\n";
                await socket.SendAsync(Encoding.ASCII.GetBytes(request), Ct);
            }
            // The first byte of each answer: from here on the server has all that it will hold for this client.
            foreach (var socket in sockets)
            {
                Assert.Equal(
                    1,
                    await socket.ReceiveAsync(new byte[1], Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct)
                );
            }
            var growth = (double)(Held() - before) / document.Length;
            output.WriteLine(
                string.Create(CultureInfo.InvariantCulture, $"{growth:0.00} documents of {document.Length}")
            );
            Assert.True(growth <= 5, $"{growth:0.00} documents are held.");
        }
        finally
        {
            sockets.ForEach(socket => socket.Dispose());
        }

        long Held()
        {
            server.Log.Clear(); // the log of the test holds some KB per request
            return GC.GetTotalMemory(forceFullCollection: true);
        }
    }
}
