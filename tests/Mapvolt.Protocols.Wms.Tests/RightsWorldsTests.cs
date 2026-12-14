using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// Made-up documents and requests against the rule of <see cref="WorldLayer.IsVisibleTo"/>, compared byte for byte on
/// the wire with a server that never had the hidden layers.
/// </summary>
public sealed class RightsWorldsTests
{
    private static int Number(string name, int usual) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), CultureInfo.InvariantCulture, out var n) ? n : usual;

    private static string StartOf(string answer) =>
        answer[..(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)];

    /// <summary>Only these two headers of a document may tell that there are clients. Other tests look at them.</summary>
    private static string Comparable(string answer)
    {
        var lines = StartOf(answer)
            .Split("\r\n")
            .Where(line =>
                !line.StartsWith("Cache-Control", StringComparison.Ordinal) && line != "Server-Timing: parse;dur=a time" // that of a map goes on and is compared
            );
        return string.Join("\r\n", lines) + answer[StartOf(answer).Length..];
    }

    [Fact]
    public async Task A_hidden_layer_is_never_different_from_a_missing_one()
    {
        var random = new Random(Number("QA_SEED", 4711));
        await using var there = TestServer.Start();
        await using var gone = TestServer.Start();
        await using var open = TestServer.Start();
        using var thereWire = await Wire.OpenAsync(there.Address);
        using var goneWire = await Wire.OpenAsync(gone.Address);
        using var openWire = await Wire.OpenAsync(open.Address);
        var seen = new SortedDictionary<string, int>();
        for (var world = Number("QA_WORLDS", 60); world > 0; world--)
        {
            var layers = RightsWorlds.Layers(random, random.Next(1, 14));
            var hasAddress = random.Next(2) == 0;
            there.Snapshots.Current = RightsWorlds.Snapshot(layers, RightsWorlds.Clients, hasAddress);
            foreach (var client in (string?[])[null, .. RightsWorlds.Clients])
            {
                var visible = layers.Where(layer => layer.IsVisibleTo(client)).ToArray();
                string[] hidden = [.. layers.Except(visible).Select(layer => layer.Name)];
                gone.Snapshots.Current = RightsWorlds.Snapshot(visible, RightsWorlds.Clients, hasAddress);
                open.Snapshots.Current = RightsWorlds.Snapshot(visible, null, hasAddress);
                for (var i = Number("QA_REQUESTS", 12); i > 0; i--)
                {
                    var isMap = i > 2;
                    var query = isMap
                        ? RightsWorlds.Request(
                            random,
                            [.. layers.Select(layer => layer.Name)],
                            i % 4 == 0 ? [] : hidden
                        )
                        : RightsWorlds.Capabilities(random);
                    if (query.Length > 8_000)
                    {
                        continue; // Kestrel refuses the request line before it reaches the WMS
                    }
                    there.ClientOf = gone.ClientOf = _ => client;
                    there.Renderer.Last = gone.Renderer.Last = null;
                    var expected = await goneWire.AskAsync(query);
                    var answer = await thereWire.AskAsync(query);
                    Assert.True(expected == answer, $"{query}\nfor {client}\nexpected\n{expected}\nactual\n{answer}");
                    Assert.Equal(StartOf(expected), await thereWire.AskAsync(query, head: true));
                    Assert.Equal(StartOf(expected), await goneWire.AskAsync(query, head: true));
                    if (isMap)
                    {
                        Assert.Equal(
                            gone.Renderer.Last?.Layers.Select(l => (l.Layer.Definition.Name, l.Style.Name)),
                            there.Renderer.Last?.Layers.Select(l => (l.Layer.Definition.Name, l.Style.Name))
                        );
                    }
                    if (!answer.StartsWith("HTTP/1.1 401", StringComparison.Ordinal))
                    {
                        // A document of today that only ever had these layers. Only those two headers may differ.
                        Assert.Equal(Comparable(await openWire.AskAsync(query)), Comparable(answer));
                    }
                    var at = answer.IndexOf("code=\"", StringComparison.Ordinal);
                    var kind =
                        answer[9..12]
                        + (
                            at < 0
                                ? isMap
                                    ? " map"
                                    : " document"
                                : " " + answer[(at + 6)..].Split('"')[0]
                        );
                    seen[kind] = seen.GetValueOrDefault(kind) + 1;
                }
            }
        }
        TestContext.Current.TestOutputHelper!.WriteLine(string.Join(", ", seen));
        // The requests do reach each kind of answer, or this test would prove nothing.
        Assert.All(
            new[] { "200 map", "200 document", "401 map", "503 map", "200 LayerNotDefined", "200 StyleNotDefined" },
            kind => Assert.True(seen.GetValueOrDefault(kind) > 0, kind)
        );
    }

    /// <summary>The name stands in the text as it was sent, also behind many names that everybody may see.</summary>
    [Theory]
    [InlineData("%20lakes%20", "' lakes '"), InlineData("+lakes", "' lakes'"), InlineData("", "''")]
    [InlineData("I%C4%9ED%C4%B1R", "'IĞDıR'"), InlineData("lakes%00", "'lakes?'")]
    public async Task The_refusal_quotes_the_name_as_it_was_sent(string sent, string quoted)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = UnavailableLayerSamples
            .Full()
            .WithClients("planning")
            .WithAccess("lakes", ("planning", LayerRights.Map));
        foreach (var version in UnavailableLayerSamples.Versions)
        {
            var layers = string.Concat(Enumerable.Repeat("parcels,", 49)) + sent;
            var answer = await server.TranscriptAsync(UnavailableLayerSamples.Map(version, layers));
            Assert.StartsWith("401 ", answer);
            Assert.Contains($"LAYERS contains {quoted}, which is not a public layer of this service.", answer);
        }
    }
}
