using System.Security.Cryptography;
using System.Text;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.TypeRights;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Capabilities and schemas show the types whose features the client may take, and nothing says that there are more. A
/// document without clients answers as before.
/// </summary>
public sealed class TypeListTests
{
    private static readonly string[] _names = ["lakes", "ponds", "parcels", "offices", "roads"];

    // Each way to take a type and each way not to, for nobody and for the surveyors alike.
    private static readonly (string, LayerRights)[][] _seen =
    [
        [(Everybody, LayerRights.Features)],
        [(Everybody, LayerRights.All), (Surveyors, LayerRights.Map)],
    ];
    private static readonly (string, LayerRights)[][] _hidden =
    [
        [(Planning, LayerRights.All)],
        [(Everybody, LayerRights.Map), (Planning, LayerRights.Features)],
        [(Surveyors, LayerRights.Map)],
        [],
    ];

    private static Snapshot Show(Snapshot snapshot, int visible)
    {
        snapshot = snapshot.WithClients(Planning, Surveyors);
        for (var i = 0; i < _names.Length; i++)
        {
            var ways = (visible >> i & 1) == 1 ? _seen : _hidden;
            snapshot = snapshot.WithAccess(_names[i], ways[(visible + i) % ways.Length]);
        }
        return snapshot;
    }

    /// <summary>
    /// Byte for byte the answers of a server whose configuration never had the hidden types: names, texts, boxes, the
    /// order, the length, and the headers that say whether to keep the answer. All sets of types during outages, on one
    /// server and with one revision, so nothing may be remembered from one snapshot to the next.
    /// </summary>
    [Fact]
    public async Task The_documents_are_those_of_a_server_without_the_hidden_types()
    {
        await using var there = TestServer.Start();
        await using var gone = TestServer.Start();
        Snapshot[] states =
        [
            Full(),
            Full().Without(["lakes"]),
            Full().Without(["lakes", "roads"], extentKnown: false),
            Full().Without(_names),
        ];
        for (var visible = 0; visible < 1 << _names.Length; visible++)
        {
            var hidden = _names.Where((_, i) => (visible >> i & 1) == 0).ToArray();
            foreach (var state in states)
            {
                there.Snapshots.Current = Show(state, visible);
                gone.Snapshots.Current = Show(state, visible).Never(hidden);
                foreach (var query in new[] { GetCapabilities, Describe() })
                {
                    foreach (var client in new[] { null, Surveyors })
                    {
                        var expected = await gone.TranscriptAsync(query, client);
                        var actual = await there.TranscriptAsync(query, client);
                        Assert.True(expected == actual, $"{visible} {query} {client}\n{expected}\n\n{actual}");
                    }
                }
            }
        }
    }

    /// <summary>While clients exist, the next one may get another document at the same address.</summary>
    [Theory]
    [InlineData(null), InlineData("https://maps.example.org/gis")]
    public async Task With_clients_no_capabilities_are_kept(string? address)
    {
        await using var server = TestServer.Start();
        var full = Full() with { Server = Samples.Server(publicUrl: address) };
        var kept = address is null ? "max-age=60, private" : "max-age=60"; // as HttpClient writes it
        server.Snapshots.Current = full;
        Assert.Contains($"\nCache-Control: {kept}\n", await server.TranscriptAsync(GetCapabilities));
        server.Snapshots.Current = Show(full, visible: 31);
        Assert.Contains("\nCache-Control: no-store\n", await server.TranscriptAsync(GetCapabilities));
        Assert.Contains("\nCache-Control: no-store\n", await server.TranscriptAsync(GetCapabilities, Planning));
    }

    /// <summary>Questions to a document without clients: types, schemas, pages, mistakes and an outage, GET and HEAD.</summary>
    private static readonly string[] _questions =
    [
        GetCapabilities,
        Describe(),
        Describe("lakes,parcels"),
        Describe("ponds"),
        Describe("nosuch"),
        Describe("rivers"),
        Features("lakes"),
        Features("mapvolt:lakes", "&RESULTTYPE=hits"),
        Features("lakes", "&COUNT=1&STARTINDEX=1&OUTPUTFORMAT=application/json"),
        Features("lakes", Equal("name", "x")),
        Features("lakes", Equal("nosuch", "x")),
        Features("ponds"),
        Features("nosuch"),
        Features("Lakes"),
        Features("offices", "&COUNT=x"),
        Features("lakes,parcels"),
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature",
        "SERVICE=WFS&REQUEST=Transaction",
        "",
    ];

    /// <summary>SHA-256 of all answers of commit 76cd065, the last one before the WFS asked for rights.</summary>
    [Fact]
    public async Task Every_answer_without_clients_is_as_before()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full().Without(["ponds"]);
        var all = new StringBuilder();
        foreach (var query in _questions)
        {
            all.Append(await server.TranscriptAsync(query)).Append("\n\n");
            all.Append(await server.TranscriptAsync(query, head: true)).Append("\n\n");
        }
        var actual = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())));
        Assert.True("4a3638b9a86eeb95a147506f839284f3a822910f52b5d6019998e06c58153cb4" == actual, $"{actual}\n{all}");
    }

    /// <summary>A key of another document, or of an earlier revision, has no meaning here and does no harm.</summary>
    [Fact]
    public async Task Without_clients_a_client_changes_nothing()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full().Without(["ponds"]);
        foreach (var query in _questions)
        {
            Assert.Equal(await server.TranscriptAsync(query), await server.TranscriptAsync(query, Planning));
        }
    }

    /// <summary>
    /// A snapshot that has rights and forgot its clients is a fault of ours. It must not open anything, whoever asks, and
    /// there is no key to ask for: the answers are those of a server that never had the layer, also whether to keep them.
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
            foreach (var query in _questions)
            {
                var expected = await gone.TranscriptAsync(query);
                Assert.Equal(expected, await there.TranscriptAsync(query));
                Assert.Equal(expected, await there.TranscriptAsync(query, Planning));
            }
        }
        Assert.DoesNotContain(there.Source.Queries, query => query.Layer.Definition.Name == "lakes");
    }
}
