using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// The start of the document is written for each request and the rest is shared. A client must not see that: the bytes
/// are those that commit 00d1ed1 sent, which wrote every document as a whole.
/// </summary>
public sealed class CapabilitiesBytesTests
{
    private const string Stored = "http://maps.example.org"; // the address in the files of the folder documents

    // For Host, from the shortest to the longest that is accepted.
    private static readonly string[] _hosts = ["a", "maps.example.org:8443", "[::1]:81", new('h', 250)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Not EPSG:3857 for layers: its numbers can differ in the last bit between processors.
    private static Snapshot InDegrees(Snapshot snapshot) =>
        Samples.WithCrs(snapshot, FakeProjection.Wgs84, FakeProjection.Tm30);

    /// <summary>The ponds with their odd texts, and the lakes, which cannot be drawn and have no known extent.</summary>
    private static Snapshot Two(string? publicUrl = null)
    {
        var full = Full();
        CompiledLayer[] layers = [.. full.InOrder.Where(layer => layer.Definition.Name is "lakes" or "ponds")];
        var server = Samples.Server("İzmir <&> \"ılık\" ]]> \u0001", publicUrl);
        return InDegrees(Samples.Snapshot(server, layers)).Without(["lakes"], extentKnown: false);
    }

    private static Snapshot Without(Snapshot snapshot) =>
        snapshot with
        {
            InOrder = [],
            Layers = FrozenDictionary<string, CompiledLayer>.Empty,
        };

    private static string Read(string version) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "documents", $"capabilities-{version}.txt"))[..^1];

    /// <summary>Reads so many bytes at a time, as a client may.</summary>
    private static async Task<byte[]> ReadInPiecesAsync(HttpResponseMessage response, int size)
    {
        await using var body = await response.Content.ReadAsStreamAsync(Ct);
        using var all = new MemoryStream();
        var piece = new byte[size];
        while (await body.ReadAsync(piece, Ct) is > 0 and var count)
        {
            all.Write(piece, 0, count);
        }
        return all.ToArray();
    }

    /// <summary>1.1.0 and 1.0.0 get the document of 1.1.1.</summary>
    [Theory]
    [InlineData("1.3.0", "1.3.0")]
    [InlineData("1.1.1", "1.1.1")]
    [InlineData("1.1.0", "1.1.1")]
    [InlineData("1.0.0", "1.1.1")]
    public async Task The_document_is_the_stored_one_with_the_address_of_the_request(string asked, string written)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Two();
        foreach (var host in _hosts)
        {
            foreach (var size in new[] { 1, 7, 64 * 1024 })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/wms?" + Capabilities(asked));
                request.Headers.Host = host;
                using var response = await server.Client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    Ct
                );
                var text = Encoding.UTF8.GetString(await ReadInPiecesAsync(response, size));
                Assert.Equal(Read(written).Replace(Stored, $"http://{host}", StringComparison.Ordinal), text);
            }
        }

        server.Snapshots.Current = Two("https://maps.example.org/a&b");
        using var configured = await server.AskAsync(Capabilities(asked), "evil.example");
        Assert.Equal(
            Read(written).Replace(Stored, "https://maps.example.org/a&amp;b", StringComparison.Ordinal),
            await configured.Content.ReadAsStringAsync(Ct)
        );
    }

    /// <summary>SHA-256 for the worlds that no file shows. The message holds the whole document.</summary>
    [Theory]
    [InlineData("no layer", "1.3.0", "d576aaee0dde1e94a5ff3efe7bfbe8c232c3a7131cf1eefd375cd25d9c818cfe")]
    [InlineData("no layer", "1.1.1", "087064cda6eb631e9d4d13927a3119ae86eba7f2b909ab6cbc5b775c7988f62d")]
    [InlineData("300 layers", "1.3.0", "2ac1435f4d9631cf1ec93f8b6cf5ca1bbb4172f5c9be7b617fa063d08beefef9")]
    [InlineData("300 layers", "1.1.1", "b1b1da7ed8dcd7c646e9056d7db806c02246e5697e27209915ef35908a1452d5")]
    public async Task Other_documents_are_byte_for_byte_as_before(string world, string version, string sha256)
    {
        await using var server = TestServer.Start();
        var box = new Box(26, 36, 45, 42);
        var layers = Enumerable.Range(0, 300).Select(i => Samples.Layer($"l{i}", FakeProjection.Wgs84, box, "a", "b"));
        server.Snapshots.Current =
            world == "no layer" ? Without(Samples.Snapshot()) : InDegrees(Samples.Snapshot(null, [.. layers]));

        using var response = await server.AskAsync(Capabilities(version), "maps.example.org");
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);

        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Assert.True(sha256 == actual, $"{actual}\n{Encoding.UTF8.GetString(bytes)}");
    }

    /// <summary>The length depends on the address. All answers come over one connection, so a wrong one is noticed.</summary>
    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task The_length_is_right_for_every_address_with_get_and_head(string version)
    {
        await using var server = TestServer.Start();
        var lengths = new HashSet<long?>();
        foreach (var host in _hosts)
        {
            using var head = await server.AskAsync(Capabilities(version), host, head: true);
            using var get = await server.AskAsync(Capabilities(version), host);
            var body = await get.Content.ReadAsByteArrayAsync(Ct);

            Assert.Equal(body.Length, get.Content.Headers.ContentLength);
            Assert.Equal(body.Length, head.Content.Headers.ContentLength);
            Assert.Equal(get.Content.Headers.ContentType, head.Content.Headers.ContentType);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync(Ct));
            lengths.Add(body.Length);
        }
        Assert.Equal(_hosts.Length, lengths.Count);
    }
}
