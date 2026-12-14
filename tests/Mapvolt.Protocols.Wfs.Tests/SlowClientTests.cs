using System.Net.Sockets;
using System.Text;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// The rule itself is tested with PacedWriter in the tests of the WMS. Here: the WFS uses it. Real sockets, and a
/// document of 4 MB, far more than the buffers of the system hold.
/// </summary>
public sealed class SlowClientTests
{
    private const int Length = 4_000_000;

    private static TestServer Start(SlowClientRule rule, MinDataRate? rateOfKestrel)
    {
        var server = TestServer.Start(rule, rateOfKestrel);
        server.Snapshots.Current = Snapshot(null, Layer("long", text: new string('x', Length)));
        return server;
    }

    [Fact]
    public void The_product_has_the_same_rule_as_the_wms() =>
        Assert.Equal(
            new SlowClientRule(8_000, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)),
            new WfsOptions { PublicAddress = (_, _) => "" }.SlowClients
        );

    /// <summary>Kestrel has no rule of its own here, so only ours can end the request.</summary>
    [Fact]
    public async Task A_client_that_reads_nothing_is_disconnected()
    {
        var rule = new SlowClientRule(80_000, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        await using var server = Start(rule, rateOfKestrel: null);
        using var client = await AskAsync(server);

        await TestServer.UntilAsync(() => server.Finished == 1, "the end of a client that reads nothing");

        var (head, promised, received) = await ReadAsync(client);
        Assert.StartsWith("HTTP/1.1 200", head, StringComparison.Ordinal);
        // The length was promised and not kept, so nobody takes this for a whole document.
        Assert.True(promised > Length, head);
        Assert.True(received < promised, $"{received} of {promised} bytes");
    }

    /// <summary>
    /// Our rule allows the pause, that of Kestrel does not. PacedWriter says why its rule must be off for the body.
    /// A slow machine makes the pause longer, which changes nothing.
    /// </summary>
    [Fact]
    public async Task The_rule_of_kestrel_does_not_cut_a_client_that_ours_allows()
    {
        var rule = new SlowClientRule(1, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));
        var kestrel = new MinDataRate(bytesPerSecond: 100_000_000, gracePeriod: TimeSpan.FromSeconds(1.5));
        await using var server = Start(rule, kestrel);
        using var client = await AskAsync(server);

        await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var (head, promised, received) = await ReadAsync(client);
        Assert.StartsWith("HTTP/1.1 200", head, StringComparison.Ordinal);
        Assert.True(promised > Length, head);
        Assert.Equal(promised, received);
    }

    /// <summary>A client that has sent its request and has read nothing yet.</summary>
    internal static async Task<Socket> AskAsync(TestServer server, string host = "x")
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ReceiveBufferSize = 8 * 1024,
        };
        await client.ConnectAsync(server.Address.Host, server.Address.Port, ct);
        var request = $"GET /wfs?{TestServer.GetCapabilities} HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n";
        await client.SendAsync(Encoding.ASCII.GetBytes(request), ct);
        return client;
    }

    /// <summary>All that comes until the server ends the connection, in any way.</summary>
    private static async Task<(string Head, long Promised, long Received)> ReadAsync(Socket client)
    {
        using var all = new MemoryStream();
        var buffer = new byte[64 * 1024];
        try
        {
            while (await client.ReceiveAsync(buffer, TestContext.Current.CancellationToken) is var count and > 0)
            {
                all.Write(buffer, 0, count);
            }
        }
        catch (SocketException)
        {
            // A reset is an end too.
        }
        var text = Encoding.Latin1.GetString(all.ToArray());
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(end > 0, "The answer has no end of its headers.");
        var head = text[..end];
        const string Name = "Content-Length: ";
        var at = head.IndexOf(Name, StringComparison.Ordinal);
        var promised = at < 0 ? -1 : long.Parse(head[(at + Name.Length)..].Split('\r')[0], null);
        return (head, promised, text.Length - end - 4);
    }
}
