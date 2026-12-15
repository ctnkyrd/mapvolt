using System.Collections.Frozen;
using System.Text;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.TypeRights;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Made-up documents with clients: names that differ in little, odd namespaces, layers without a key, for one service
/// only, or away. For each client every answer equals that of a server that never had the layers it may not take.
/// </summary>
public sealed class TypeWorldTests
{
    private static readonly string[] _clients = ["alpha", "Alpha", "alpha2"];

    private static readonly string[] _names =
    [
        "lakes",
        "Lakes",
        "lake",
        "lakes2",
        "göl",
        "GÖL",
        "İl",
        "il",
        "a",
        "b",
        "x_y",
        "\u00e9",
        "e\u0301",
        new string('n', 40),
        new string('n', 41),
        "public",
        "alpha",
        "mapvolt",
        "FeatureType",
        "wfs",
    ];

    private static readonly string?[] _namespaces =
    [
        null,
        "",
        "urn:x",
        "http://a.example/?a=1&b=<c>\"'",
        "http://www.opengis.net/wfs/2.0",
        "urn:mapvolt:features",
    ];

    private static bool Takes(LayerDefinition layer, string? client)
    {
        var rights = LayerRights.None;
        foreach (var (who, what) in layer.Access)
        {
            rights |= who == "public" || who == client ? what : LayerRights.None;
        }
        return layer.Services.HasFlag(LayerServices.Wfs) && (rights & LayerRights.Features) != 0;
    }

    private static Snapshot World(Random random)
    {
        var names = _names.ToArray();
        random.Shuffle(names);
        var layers = new List<CompiledLayer>();
        foreach (var name in names.Take(random.Next(1, names.Length)))
        {
            var access = new Dictionary<string, LayerRights>();
            if (random.Next(3) == 0)
            {
                access["public"] = (LayerRights)random.Next(1, 4);
            }
            foreach (var client in _clients.Where(_ => random.Next(2) == 0))
            {
                access[client] = (LayerRights)random.Next(4);
            }
            var layer = Samples.Layer(
                name,
                random.GetItems([Samples.Wgs84, Samples.Mercator, Samples.Tm30], 1)[0],
                random.Next(4) == 0 ? null : new Box(26, 36, 30 + random.Next(10), 40),
                title: random.Next(3) == 0 ? $"Başlık <{name}> & \u0001" : null,
                text: random.Next(3) == 0 ? $"secret {name}\r\n]]> <wfs:FeatureType " : "",
                key: random.Next(8) == 0 ? [] : null,
                services: random.Next(6) switch
                {
                    0 => LayerServices.Wms,
                    1 => LayerServices.Wfs,
                    _ => LayerServices.Wms | LayerServices.Wfs,
                }
            );
            layers.Add(
                layer with
                {
                    Definition = layer.Definition with { Access = access.ToFrozenDictionary(StringComparer.Ordinal) },
                }
            );
        }
        var server = Samples.Server(
            featureNamespace: random.GetItems(_namespaces, 1)[0],
            publicUrl: random.Next(2) == 0 ? null : "https://maps.example.org/gis"
        );
        var snapshot = Samples.Snapshot(server, [.. layers]).WithClients(_clients);
        var away = layers.Select(layer => layer.Definition.Name).Where(_ => random.Next(4) == 0).ToArray();
        return away.Length == 0 ? snapshot : snapshot.Without(away, extentKnown: random.Next(2) == 0);
    }

    private static string Names(Random random, IReadOnlyList<string> pool)
    {
        var count = random.Next(1, 4);
        var names = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var name = random.GetItems([.. pool, "nosuch", "Nosuch"], 1)[0];
            names.Add(
                random.Next(6) switch
                {
                    0 => "mapvolt:" + name,
                    1 => name.ToUpperInvariant(),
                    2 => Uri.EscapeDataString(name).Replace("a", "%61", StringComparison.Ordinal),
                    _ => Uri.EscapeDataString(name),
                }
            );
        }
        return string.Join(random.Next(5) == 0 ? "%2C" : ",", names);
    }

    private static string Query(Random random, IReadOnlyList<string> pool)
    {
        var names = Names(random, pool);
        var more = random.Next(8) switch
        {
            0 => "&RESULTTYPE=hits",
            1 => "&COUNT=x",
            2 => $"&TYPENAME={Names(random, pool)}",
            3 => $"&TYPENAME={names}",
            4 => "&OUTPUTFORMAT=application/json",
            _ => "",
        };
        return random.Next(5) switch
        {
            0 => GetCapabilities,
            1 => Describe(),
            2 => Describe(names) + more,
            _ => Features(names, more),
        };
    }

    [Fact]
    public async Task For_every_client_the_answers_are_those_of_a_server_without_the_hidden_types()
    {
        var random = new Random(20261215);
        await using var there = TestServer.Start();
        await using var gone = TestServer.Start();
        for (var world = 0; world < 40; world++)
        {
            var snapshot = World(random);
            var all = snapshot.InOrder.Select(l => l.Definition).Concat(snapshot.Unavailable.Select(l => l.Definition));
            var pool = all.Select(layer => layer.Name).ToArray();
            foreach (var client in _clients.Prepend(null))
            {
                var hidden = all.Where(layer => !Takes(layer, client)).Select(layer => layer.Name).ToArray();
                there.Snapshots.Current = snapshot;
                gone.Snapshots.Current = snapshot.Never(hidden);
                for (var i = 0; i < 25; i++)
                {
                    var query = Query(random, pool);
                    var expected = await gone.TranscriptAsync(query, client);
                    var actual = await there.TranscriptAsync(query, client);
                    Assert.True(
                        expected == actual,
                        $"world {world}, {client ?? "nobody"}, hidden {string.Join('|', hidden)}\n{query}\n{expected}\n\n{actual}"
                    );
                    Assert.Equal(StartOf(expected), await there.TranscriptAsync(query, client, head: true));
                }
            }
        }
    }
}
