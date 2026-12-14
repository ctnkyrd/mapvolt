using System.Net.Sockets;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>All clients get the same bytes of a document. What one of them does must not reach the others.</summary>
public sealed class CapabilitiesSharedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>About 1 MB, so that most of it is still on the server while the client does not read.</summary>
    private static Snapshot Large(string title)
    {
        var layer = Samples.Layer("parcels", FakeProjection.Wgs84, new Box(26, 36, 45, 42), "default");
        var definition = layer.Definition with { Title = title, Abstract = new string(title[0], 1_000_000) };
        layer = layer with { Definition = definition };
        return Samples.Snapshot(Samples.Server(title), layer);
    }

    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task A_client_that_reads_over_a_change_gets_the_document_that_it_began(string version)
    {
        await using var server = TestServer.Start(slowClients: SlowClientRule.Default); // with small buffers
        server.Snapshots.Current = Large("before");
        var expected = await server.Client.GetByteArrayAsync($"/wms?{Capabilities(version)}", Ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/wms?{Capabilities(version)}");
        using var slow = await server.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        await using var body = await slow.Content.ReadAsStreamAsync(Ct);
        using var got = new MemoryStream();
        got.WriteByte((byte)body.ReadByte());
        server.Snapshots.Current = Large("afterwards");
        var next = await server.Client.GetStringAsync($"/wms?{Capabilities(version)}", Ct);
        Assert.DoesNotContain("before", next);
        GC.Collect(); // nothing but this answer holds the old document now

        await body.CopyToAsync(got, Ct);
        Assert.Equal(expected.Length, slow.Content.Headers.ContentLength);
        Assert.True(expected.AsSpan().SequenceEqual(got.ToArray()), "The bytes differ.");
    }

    /// <summary>The host is asked for the picture side between the choice of the snapshot and the first byte.</summary>
    [Fact]
    public async Task A_change_during_a_request_does_not_mix_two_documents()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Large("before");
        server.PictureSide = () =>
        {
            server.Snapshots.Current = Large("afterwards");
            return 4096;
        };
        var text = await server.Client.GetStringAsync($"/wms?{Capabilities("1.3.0")}", Ct);
        Assert.Contains("<Title>before</Title>", text);
        Assert.DoesNotContain("afterwards", text);
    }

    [Fact]
    public async Task Clients_that_leave_in_the_middle_spoil_nothing_and_are_no_error()
    {
        await using var server = TestServer.Start(slowClients: SlowClientRule.Default);
        server.Snapshots.Current = Large("before");
        var expected = await server.Client.GetByteArrayAsync($"/wms?{Capabilities("1.3.0")}", Ct);
        for (var i = 0; i < 20; i++)
        {
            using var client = new TcpClient(server.Address.Host, server.Address.Port);
            var request = $"GET /wms?{Capabilities("1.3.0")} HTTP/1.1\r\nHost: host{i}\r\n\r\n";
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request), Ct);
            Assert.Equal(1, await client.GetStream().ReadAsync(new byte[1], Ct));
        }

        var got = await server.Client.GetByteArrayAsync($"/wms?{Capabilities("1.3.0")}", Ct);
        Assert.Equal(expected, got);
        Assert.DoesNotContain(server.Log.Lines, line => line.Level >= LogLevel.Warning);
    }
}
