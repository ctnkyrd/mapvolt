using System.Text;
using System.Xml.Linq;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>A server with the layers of the recordings and a source of three rows, and what every answer of GetFeature has.</summary>
internal static class FeatureServer
{
    internal const string Get = "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels";
    internal const string WfsAddress = TestServer.DefaultAddress + "/wfs?";

    internal static TestServer Start(Snapshot? snapshot = null, int rows = 3)
    {
        var server = TestServer.Start();
        server.Snapshots.Current = snapshot ?? Filters.Document;
        server.Source.Rows = FakeFeatures.Numbered(rows);
        return server;
    }

    /// <summary>The text of a page or of hits, after the checks that hold for each of them.</summary>
    internal static async Task<string> AnswerAsync(TestServer server, string query, string type = OutputFormats.Gml)
    {
        using var response = await server.GetAsync(query);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(200 == (int)response.StatusCode, $"{(int)response.StatusCode} for {query}\n{body}");
        Assert.Equal(type, response.Content.Headers.GetValues("Content-Type").Single());
        Assert.Equal(Encoding.UTF8.GetByteCount(body), response.Content.Headers.ContentLength);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString()); // data can change at any time
        Assert.False(response.Headers.Contains("Server-Timing"), "Server-Timing tells about hidden rows");
        return body;
    }

    internal static async Task<XElement> PageAsync(TestServer server, string query) =>
        XElement.Parse(await AnswerAsync(server, query));
}
