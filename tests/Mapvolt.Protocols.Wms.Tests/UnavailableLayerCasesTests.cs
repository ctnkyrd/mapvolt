using System.Collections.Frozen;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>Cases of unavailable layers that were found while the finished code was tested.</summary>
public sealed class UnavailableLayerCasesTests
{
    /// <summary>
    /// Document, headers, map and refusal belong to the snapshot whose revision the answer shows. The snapshots change
    /// as fast as they can, so a request that looks twice is found after a few hundred requests.
    /// </summary>
    [Fact]
    public async Task One_request_uses_one_snapshot()
    {
        await using var server = TestServer.Start();
        // Even revisions can draw everything, odd ones miss the lakes.
        Snapshot[] snapshots =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(i =>
                    (i % 2 == 0 ? Full() : Full().Without(["lakes"], reason: $"Reason {i}.")) with
                    {
                        Revision = i,
                        Server = Samples.Server($"Title {i}"),
                    }
                ),
        ];
        server.Snapshots.Current = snapshots[0];

        var requests = Task.WhenAll(Enumerable.Range(0, 8).Select(AskAsync));
        for (var i = 0; !requests.IsCompleted; i++)
        {
            server.Snapshots.Current = snapshots[i % snapshots.Length];
            await Task.Yield();
        }
        await requests;

        async Task AskAsync(int client)
        {
            await Task.Yield();
            for (var i = client; i < client + 500; i++)
            {
                var version = Versions[i % 2];
                var isMap = i % 3 == 0;
                using var response = await server.GetAsync(
                    isMap ? Map(version, "parcels,lakes") : Capabilities(version)
                );
                var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var revision = int.Parse(response.Headers.GetValues("Mapvolt-Revision").Single());
                var outage = revision % 2 == 1;

                var normal = isMap ? null : "private, max-age=60";
                TestServer.AssertCache(outage ? "no-store" : normal, response);
                Assert.Equal(outage && isMap ? 503 : 200, (int)response.StatusCode);
                if (outage || !isMap)
                {
                    Assert.Contains(isMap ? $"Reason {revision}." : $"<Title>Title {revision}</Title>", text);
                }
            }
        }
    }

    [Theory]
    [InlineData("application/vnd.ogc.se_xml"), InlineData("application/vnd.ogc.se_blank")]
    public async Task The_other_long_names_of_exceptions_change_nothing(string exceptions)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full().Without(["lakes"]);
        foreach (var version in Versions)
        {
            var query = Map(version, "parcels,lakes", change: $"EXCEPTIONS={exceptions}");
            var (code, text) = await server.GetErrorAsync(query, 503);
            Assert.Null(code);
            Assert.Contains(Silent, text);
        }
    }

    [Fact]
    public async Task The_root_around_one_point_has_an_area_and_a_wfs_layer_without_an_extent_does_not_count()
    {
        await using var server = TestServer.Start();
        var ponds = Full().Without(["ponds"]).Unavailable[0] with { Index = 0 };
        var only = Full() with
        {
            InOrder = [],
            Layers = FrozenDictionary<string, CompiledLayer>.Empty,
            Unavailable = [ponds],
        };
        var document = await server.ReadCapabilitiesAsync(only, "1.1.1");
        var boxes = document.Descendants("LatLonBoundingBox").Select(box => box.ToString()).ToArray();
        Assert.Equal([boxes[1], boxes[1]], boxes); // the root is as wide as the layer, not a point

        server.Snapshots.Current = Samples.Snapshot(); // "hidden" has no extent
        using var response = await server.GetAsync(Capabilities("1.3.0"));
        TestServer.AssertCache("private, max-age=60", response);
    }
}
