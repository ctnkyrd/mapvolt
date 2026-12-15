using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Bytes that a browser would encode, sent as they are: the links stay well formed and lead on.</summary>
public sealed class RawQueryTests
{
    [Theory]
    [InlineData("foo=a\"b<c>d\\e'f")]
    [InlineData("foo=ığşİ")]
    [InlineData("foo=a{b}c|d^e`f")]
    [InlineData("f\"o<o=1")]
    public async Task Links_of_a_raw_query_are_well_formed(string extra)
    {
        await using var server = Start(rows: 3);
        foreach (var json in new[] { false, true })
        {
            var query = $"{Get}&{extra}&COUNT=1" + (json ? "&OUTPUTFORMAT=json" : "");
            var (status, body) = await RawGetAsync(server, query);
            if (status != 200)
            {
                Assert.True(status == 400, $"{status}: {body}");
                continue;
            }
            string next;
            if (json)
            {
                using var document = JsonDocument.Parse(body);
                next = document.RootElement.GetProperty("links")[0].GetProperty("href").GetString()!;
            }
            else
            {
                next = XElement.Parse(body).Attribute("next")!.Value;
            }
            Assert.StartsWith(WfsAddress, next, StringComparison.Ordinal);
            Assert.Contains(extra, next, StringComparison.Ordinal);
            var (again, _) = await RawGetAsync(server, next[WfsAddress.Length..]);
            Assert.Equal(200, again);
        }
        server.AssertIdle();
    }

    private static async Task<(int Status, string Body)> RawGetAsync(TestServer server, string query)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(server.Address.Host, server.Address.Port, TestContext.Current.CancellationToken);
        await using var stream = client.GetStream();
        var head = $"GET /wfs?{query} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(head), TestContext.Current.CancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        var status = int.Parse(text.AsSpan(9, 3), provider: System.Globalization.CultureInfo.InvariantCulture);
        var at = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return (status, text[(at + 4)..]);
    }
}
