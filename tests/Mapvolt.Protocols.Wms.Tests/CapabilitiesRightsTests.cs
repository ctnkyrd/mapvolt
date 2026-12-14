using System.Text;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wms.Tests.RightsSamples;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>Capabilities show the layers whose map the client may see, and nothing says that there are more.</summary>
public sealed class CapabilitiesRightsTests
{
    private static readonly string[] _names = ["lakes", "parcels", "ponds", "roads"];

    // Each way to see a layer and each way not to, for nobody and for the surveyors alike.
    private static readonly (string, LayerRights)[][] _seen =
    [
        [(LayerDefinition.Public, LayerRights.Map)],
        [(LayerDefinition.Public, LayerRights.All), (Surveyors, LayerRights.Features)],
    ];
    private static readonly (string, LayerRights)[][] _hidden =
    [
        [(Planning, LayerRights.All)],
        [(LayerDefinition.Public, LayerRights.Features), (Planning, LayerRights.Map)],
        [(Surveyors, LayerRights.Features)],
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

    /// <summary>Only these two headers may tell that the document has clients. They have tests of their own.</summary>
    private static string Comparable(string transcript) =>
        string.Join(
            '\n',
            transcript
                .Split('\n')
                .Where(line => !line.StartsWith("Cache-Control: ") && !line.StartsWith("Server-Timing: "))
        );

    /// <summary>The server takes longer for more layers, also for those that it does not show, and measures it itself.</summary>
    [Theory]
    [InlineData(null), InlineData(Surveyors)]
    public async Task No_time_tells_how_many_layers_are_hidden(string? client)
    {
        await using var server = TestServer.Start();
        foreach (var version in Versions)
        {
            server.Snapshots.Current = Full();
            Assert.Contains("Server-Timing: ", await server.TranscriptAsync(Capabilities(version), client));
            server.Snapshots.Current = Show(Full(), visible: 1);
            Assert.DoesNotContain("Server-Timing: ", await server.TranscriptAsync(Capabilities(version), client));
        }
    }

    /// <summary>
    /// The document is byte for byte the one of a server whose configuration never had the hidden layers: their names
    /// and texts, the boxes of the root, the scale hints, the order and the length. All sets of layers during all kinds
    /// of outages, on one server and with one revision, so nothing may be remembered from one snapshot to the next.
    /// </summary>
    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1")]
    public async Task The_document_is_that_of_a_server_without_the_hidden_layers(string version)
    {
        await using var server = TestServer.Start();
        Snapshot[] states =
        [
            Full(),
            Full().Without(["lakes"]),
            Full().Without(["lakes", "roads"], extentKnown: false),
            Full().Without([.. _names, "offices"]),
        ];
        for (var visible = 0; visible < 1 << _names.Length; visible++)
        {
            string[] hidden = [.. _names.Where((_, i) => (visible >> i & 1) == 0)];
            foreach (var state in states)
            {
                // Without clients, so this one is written as it was before there were rights.
                server.Snapshots.Current = state.Never(hidden);
                var expected = Comparable(await server.TranscriptAsync(Capabilities(version)));
                server.Snapshots.Current = Show(state, visible);
                // Without any public layer, nobody gets no document at all.
                foreach (var client in visible == 0 ? new string?[] { Surveyors } : [null, Surveyors])
                {
                    var answer = await server.TranscriptAsync(Capabilities(version), client);
                    Assert.True(
                        expected == Comparable(answer),
                        $"For {client ?? "nobody"} without {string.Join(", ", hidden)}:\n{answer}\nExpected:\n{expected}"
                    );
                }
            }
        }
    }

    /// <summary>What one client adds to the public layers is its own.</summary>
    [Fact]
    public async Task Each_client_gets_the_public_layers_and_its_own_in_the_order_of_the_document()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full()
            .WithClients(Planning, Surveyors, "guest")
            .WithAccess("lakes", (Planning, LayerRights.Map))
            .WithAccess("parcels", (Surveyors, LayerRights.All), (Planning, LayerRights.Features))
            .WithAccess("roads", (Surveyors, LayerRights.Map), (Planning, LayerRights.All));
        foreach (var round in new[] { 1, 2 })
        {
            foreach (var version in Versions)
            {
                foreach (
                    var (client, layers) in new (string?, string[])[]
                    {
                        (null, ["ponds"]),
                        (Planning, ["lakes", "ponds", "roads"]),
                        (Surveyors, ["parcels", "ponds", "roads"]),
                        ("guest", ["ponds"]),
                    }
                )
                {
                    var text = await server.TranscriptAsync(Capabilities(version), client);
                    Assert.Equal(
                        layers,
                        _names
                            .Where(name => text.Contains($"<Name>{name}</Name>", StringComparison.Ordinal))
                            .OrderBy(name => text.IndexOf($"<Name>{name}</Name>", StringComparison.Ordinal))
                    );
                    Assert.DoesNotContain("offices", text); // only for WFS
                }
            }
        }
    }

    /// <summary>
    /// While clients exist nobody keeps a document, whoever asks: the same address has another one for the next client.
    /// So the rule does not show either that a hidden layer is lost.
    /// </summary>
    [Theory]
    [InlineData(null), InlineData("https://maps.example.org")]
    public async Task While_clients_exist_no_document_is_kept(string? publicUrl)
    {
        await using var server = TestServer.Start();
        foreach (var state in new[] { Full(), Full().Without(["lakes"]), Full().Without(["roads"]) })
        {
            server.Snapshots.Current = Show(state, 0b1110) with { Server = Samples.Server(publicUrl: publicUrl) };
            foreach (var version in new[] { "1.3.0", "1.1.1", "1.1.0", "1.0.0", "1.1.1&FORMAT=text/xml" })
            {
                foreach (var client in new[] { null, Planning, Surveyors })
                {
                    using var response = await server.AskAsync(Capabilities(version), client: client);
                    Assert.Equal(200, (int)response.StatusCode);
                    TestServer.AssertCache("no-store", response);
                }
            }
        }
    }

    /// <summary>All answers come over one connection, so a wrong length is noticed by the next request.</summary>
    [Theory]
    [InlineData("1.3.0"), InlineData("1.1.1"), InlineData("1.1.0"), InlineData("1.0.0")]
    public async Task The_length_is_right_for_every_client_and_address(string version)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Show(Full(), 0b0110);
        var lengths = new HashSet<long?>();
        foreach (var client in new[] { null, Planning, Surveyors })
        {
            foreach (var host in new[] { "a", "maps.example.org:8443" })
            {
                using var head = await server.AskAsync(Capabilities(version), host, head: true, client);
                using var get = await server.AskAsync(Capabilities(version), host, client: client);
                var body = await get.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                Assert.Equal(body.Length, get.Content.Headers.ContentLength);
                Assert.Equal(body.Length, head.Content.Headers.ContentLength);
                var text = Encoding.UTF8.GetString(body);
                Assert.Equal(3, text.Split($"=\"http://{host}/").Length - 1);
                lengths.Add(body.Length);
            }
        }
        Assert.Equal(4, lengths.Count); // nobody and the surveyors see the same, planning sees more
    }
}
