using System.Security.Cryptography;
using System.Text;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wms.Tests.RightsSamples;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// A document that names no clients, as every one until now: each layer is public and no key is ever needed. The bytes of
/// the Capabilities are in <see cref="CapabilitiesBytesTests"/>.
/// </summary>
public sealed class NoClientsTests
{
    /// <summary>Maps, mistakes, unknown names and an outage, with GET and HEAD.</summary>
    private static string[] Requests(string version) =>
        [
            Map(version, "parcels"),
            Map(version, "parcels,roads", "outline,"),
            Map(version, "lakes"), // lost
            Map(version, "lakes,nosuch"),
            Map(version, "parcels,nosuch", "nosuch,"), // the style is reported, not the name
            Map(version, "nosuch"),
            Map(version, "Parcels"),
            Map(version, "parcels%20"),
            Map(version, "%70arcels"),
            Map(version, "offices"), // only for WFS
            Map(version, ","),
            Map(version, "parcels", "nosuch"),
            Map(version, "parcels", change: "BBOX=1"),
            Map(version, "nosuch", change: "BBOX=1"),
            Map(version, "nosuch", change: "VERSION="),
            Map(version, "nosuch", change: "EXCEPTIONS=BLANK"),
            Map(version, "nosuch&LAYERS=parcels"),
            $"VERSION={version}&REQUEST=GetNothing",
            "",
        ];

    /// <summary>
    /// SHA-256 of all answers of commit ad795ed, the last one before WMS asked for rights: status, headers and body. The
    /// message holds them as text.
    /// </summary>
    [Fact]
    public async Task Every_answer_is_byte_for_byte_as_before()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full().Without(["lakes"]);
        var all = new StringBuilder();
        foreach (var query in Versions.SelectMany(Requests))
        {
            all.Append(await server.TranscriptAsync(query)).Append("\n\n");
            all.Append(await server.TranscriptAsync(query, head: true)).Append("\n\n");
        }
        var actual = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())));
        Assert.True("873cbe78512f2b85431ae75bdfa0cd1634a9bdab7f86aff6e0daa2dd16f96d7e" == actual, $"{actual}\n{all}");
    }

    /// <summary>No layer for WMS is no reason to ask for a key: there is none.</summary>
    [Fact]
    public async Task Nobody_is_asked_for_a_key_that_cannot_exist()
    {
        await using var server = TestServer.Start();
        foreach (
            var snapshot in new[] { Full().Never("lakes", "parcels", "ponds", "roads"), Full().Never([.. Everything]) }
        )
        {
            server.Snapshots.Current = snapshot;
            foreach (var version in Versions)
            {
                Assert.StartsWith("200 ", await server.TranscriptAsync(Capabilities(version)));
                Assert.Contains("\"LayerNotDefined\"", await server.TranscriptAsync(Map(version, "lakes")));
            }
        }
    }

    private static IEnumerable<string> Everything => Full().InOrder.Select(layer => layer.Definition.Name);

    /// <summary>A key of another document, or of an earlier revision, has no meaning here and does no harm.</summary>
    [Fact]
    public async Task A_client_changes_nothing()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full().Without(["lakes"]);
        foreach (var query in Versions.SelectMany(version => Requests(version).Append(Capabilities(version))))
        {
            Assert.Equal(await server.TranscriptAsync(query), await server.TranscriptAsync(query, Planning));
        }
    }

    /// <summary>
    /// A snapshot that has rights and forgot its clients is a fault of ours. It must not open anything, whoever asks, and
    /// there is no key to ask for: the answers are those of a server that never had the layer.
    /// </summary>
    [Fact]
    public async Task Rights_count_also_if_the_names_of_the_clients_were_forgotten()
    {
        await using var there = TestServer.Start();
        await using var gone = TestServer.Start();
        var full = Full().WithAccess("lakes", (Planning, LayerRights.All));
        foreach (var snapshot in new[] { full, full.Without(["lakes"]), full.Without(["lakes"], extentKnown: false) })
        {
            there.Snapshots.Current = snapshot;
            gone.Snapshots.Current = snapshot.Never("lakes");
            foreach (
                var query in Versions.SelectMany(v =>
                    Requests(v).Append(Capabilities(v)).Append(Map(v, "parcels,lakes"))
                )
            )
            {
                var expected = await gone.TranscriptAsync(query);
                Assert.Equal(expected, await there.TranscriptAsync(query));
                Assert.Equal(expected, await there.TranscriptAsync(query, Planning));
            }
        }
    }
}
