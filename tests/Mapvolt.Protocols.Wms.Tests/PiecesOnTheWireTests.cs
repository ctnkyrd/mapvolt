using System.Collections.Frozen;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// The document of a client is many short parts. On the wire it has to be one body: whole, of the promised length, and
/// without a trace on the connection, whatever the client does.
/// </summary>
public sealed class PiecesOnTheWireTests
{
    private const int Piece = 32 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every second layer belongs to nobody, so each gap ends one part.</summary>
    /// <param name="first">Characters in the abstract of the first layer, which everybody sees.</param>
    private static Snapshot Gaps(int layers, int first = 1, bool withHidden = true)
    {
        static FrozenDictionary<string, LayerRights> Access(string who) =>
            new Dictionary<string, LayerRights> { [who] = LayerRights.Map }.ToFrozenDictionary();
        CompiledLayer Layer(int i)
        {
            var layer = Samples.Layer($"layer{i}", FakeProjection.Wgs84, new Box(26, 36, 45, 42), "default");
            var definition = layer.Definition with
            {
                Abstract = i == 0 ? new string('x', first) : "",
                Access = Access(i % 2 == 0 ? "public" : "other"),
            };
            return layer with { Definition = definition };
        }
        var all = Enumerable.Range(0, layers).Where(i => withHidden || i % 2 == 0).Select(Layer);
        return Samples.Snapshot(null, [.. all]) with { Clients = FrozenSet.Create("other") };
    }

    private static async Task<byte[]> RawAsync(TestServer server, string requests, int size = 64 * 1024)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(server.Address.Host, server.Address.Port, Ct);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(requests), Ct);
        var all = new MemoryStream();
        var buffer = new byte[size];
        for (int read; (read = await stream.ReadAsync(buffer, Ct)) > 0; )
        {
            all.Write(buffer, 0, read);
        }
        return all.ToArray();
    }

    private static (string Head, byte[] Body) Split(byte[] answer)
    {
        var end = answer.AsSpan().IndexOf("\r\n\r\n"u8) + 4;
        return (Encoding.ASCII.GetString(answer, 0, end), answer[end..]);
    }

    private static int LengthIn(string head)
    {
        const string Name = "\r\nContent-Length: ";
        var line = head[(head.IndexOf(Name, StringComparison.Ordinal) + Name.Length)..];
        return int.Parse(line[..line.IndexOf('\r')], CultureInfo.InvariantCulture);
    }

    private static async Task<byte[]> ReferenceAsync(string version, int layers)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Gaps(layers, withHidden: false);
        return await server.Client.GetByteArrayAsync($"/wms?{Capabilities(version)}", Ct);
    }

    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task Two_thousand_five_hundred_gaps_are_one_body_for_every_kind_of_client(string version)
    {
        const int Layers = 5_000;
        await using var server = TestServer.Start();
        server.Snapshots.Current = Gaps(Layers);
        var address = $"{server.Address.Host}:{server.Address.Port}";
        var expected = Encoding.UTF8.GetString(await ReferenceAsync(version, Layers));
        var query = $"/wms?{Capabilities(version)}";
        var close = $"Host: {address}\r\nConnection: close\r\n\r\n";

        // The reference comes from another port, so its address is replaced before the comparison.
        string Body(byte[] answer)
        {
            var (head, body) = Split(answer);
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", head);
            Assert.DoesNotContain("Transfer-Encoding", head);
            Assert.Equal(LengthIn(head), body.Length);
            return Ports(Encoding.UTF8.GetString(body));
        }
        expected = Ports(expected);

        Assert.Equal(expected, Body(await RawAsync(server, $"GET {query} HTTP/1.1\r\n{close}")));
        Assert.Equal(expected, Body(await RawAsync(server, $"GET {query} HTTP/1.1\r\n{close}", size: 977)));
        Assert.Equal(expected, Body(await RawAsync(server, $"GET {query} HTTP/1.0\r\nHost: {address}\r\n\r\n")));

        // HEAD, GET and HEAD in one packet. The last answer ends the connection, so nothing may stand behind it.
        var again = $"Host: {address}\r\n\r\n";
        var three = await RawAsync(
            server,
            $"HEAD {query} HTTP/1.1\r\n{again}GET {query} HTTP/1.1\r\n{again}HEAD {query} HTTP/1.1\r\n{close}"
        );
        var (first, rest) = Split(three);
        var (second, third) = Split(rest);
        Assert.Equal(LengthIn(first), LengthIn(second));
        Assert.Equal(expected, Ports(Encoding.UTF8.GetString(third, 0, LengthIn(second))));
        var (last, nothing) = Split(third[LengthIn(second)..]);
        Assert.Equal(LengthIn(first), LengthIn(last));
        Assert.Empty(nothing);
        Assert.DoesNotContain(server.Log.Lines, line => line.Level >= LogLevel.Warning);

        static string Ports(string text) =>
            System.Text.RegularExpressions.Regex.Replace(text, "http://127.0.0.1:[0-9]+/", "http://here/");
    }

    /// <summary>The whole body, and the first part, end one byte before a full piece, with it, and one byte behind it.</summary>
    [Theory]
    [InlineData("1.3.0", 1), InlineData("1.1.1", 1), InlineData("1.3.0", 3), InlineData("1.1.1", 3)]
    public async Task A_body_of_exactly_some_full_pieces_is_whole(string version, int pieces)
    {
        await using var server = TestServer.Start();
        foreach (var layers in new[] { 1, 2, 3 })
        {
            server.Snapshots.Current = Gaps(layers);
            var shortest = (await server.Client.GetByteArrayAsync($"/wms?{Capabilities(version)}", Ct)).Length;
            foreach (var length in new[] { -1, 0, 1 }.Select(more => pieces * Piece + more))
            {
                server.Snapshots.Current = Gaps(layers, 1 + length - shortest);
                for (var round = 0; round < 2; round++) // the second answer shows whether the first ended well
                {
                    var body = await server.Client.GetByteArrayAsync($"/wms?{Capabilities(version)}", Ct);
                    Assert.Equal(length, body.Length);
                    Assert.Equal((layers + 1) / 2, Encoding.UTF8.GetString(body).Split("<Name>layer").Length - 1);
                    Assert.EndsWith(
                        version == "1.3.0" ? "</WMS_Capabilities>" : "</WMT_MS_Capabilities>",
                        Encoding.UTF8.GetString(body)
                    );
                }
            }
        }
    }

    /// <summary>Clients that leave after some bytes. Nobody is told about a fault, and the next client is served.</summary>
    [Fact]
    public async Task Clients_that_leave_in_the_middle_do_no_harm()
    {
        await using var server = TestServer.Start(
            slowClients: new(1, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5))
        );
        server.Snapshots.Current = Gaps(5_000);
        var expected = await server.Client.GetByteArrayAsync($"/wms?{Capabilities("1.3.0")}", Ct);
        await Parallel.ForEachAsync(
            Enumerable.Range(0, 40),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct },
            async (i, ct) =>
            {
                using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                client.ReceiveBufferSize = 8 * 1024;
                client.LingerState = new LingerOption(i % 2 == 0, 0); // half of them with a reset
                await client.ConnectAsync(server.Address.Host, server.Address.Port, ct);
                var request = $"GET /wms?{Capabilities("1.3.0")} HTTP/1.1\r\nHost: a\r\n\r\n";
                await client.SendAsync(Encoding.ASCII.GetBytes(request), ct);
                var buffer = new byte[1 + i * 1_000];
                await client.ReceiveAsync(buffer, ct);
            }
        );
        Assert.Equal(expected, await server.Client.GetByteArrayAsync($"/wms?{Capabilities("1.3.0")}", Ct));
        Assert.DoesNotContain(server.Log.Lines, line => line.Level >= LogLevel.Warning);
        Assert.DoesNotContain(server.Log.Lines, line => line.Text.Contains("too slow", StringComparison.Ordinal));
    }

    /// <summary>The rule for slow clients holds for a body of many parts as for one of two.</summary>
    [Fact]
    public async Task A_client_that_stops_reading_between_the_gaps_is_disconnected()
    {
        await using var server = TestServer.Start(
            slowClients: new(80_000, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3))
        );
        server.Snapshots.Current = Gaps(10_000);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.ReceiveBufferSize = 8 * 1024;
        await client.ConnectAsync(server.Address.Host, server.Address.Port, Ct);
        var request = $"GET /wms?{Capabilities("1.3.0")} HTTP/1.1\r\nHost: a\r\n\r\n";
        await client.SendAsync(Encoding.ASCII.GetBytes(request), Ct);

        bool IsCut() => server.Log.Lines.Any(line => line.Text.Contains("too slow", StringComparison.Ordinal));
        for (var i = 0; !IsCut() && i < 600; i++) // a minute, for a machine that has other work
        {
            await Task.Delay(100, Ct);
        }
        Assert.True(IsCut());

        // What the system still holds, and then the end: less than was promised, so nobody takes it for the whole.
        var got = new MemoryStream();
        var buffer = new byte[64 * 1024];
        try
        {
            for (int read; (read = await client.ReceiveAsync(buffer, Ct)) > 0; )
            {
                got.Write(buffer, 0, read);
            }
        }
        catch (SocketException)
        {
            // A reset is an end too.
        }
        var (head, body) = Split(got.ToArray());
        Assert.True(body.Length < LengthIn(head), $"{body.Length} of {LengthIn(head)}");
    }
}
