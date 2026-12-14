using Mapvolt.Core;
using static Mapvolt.Protocols.Wms.Tests.RightsSamples;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// A layer that somebody may not see answers like a layer that does not exist: equal status, headers and body. The
/// text quotes the name, so the same request goes to two servers, and only one of them has the layer.
/// </summary>
public sealed class HiddenLayerTests
{
    private const string Everybody = LayerDefinition.Public;

    /// <summary>WMS shows the lakes neither to <see cref="Surveyors"/> nor to anybody without a key.</summary>
    public static TheoryData<string> Reasons =>
        [
            "of another",
            "features only",
            "nobody",
            "only for WFS",
            "only for WFS, but public",
            "lost",
            "lost with its extent",
            "lost, features only",
        ];

    private static Snapshot Hidden(string reason)
    {
        var full = Full().WithClients(Planning, Surveyors).WithAccess("roads", (Surveyors, LayerRights.Map));
        full = reason switch
        {
            "features only" or "lost, features only" => full.WithAccess(
                "lakes",
                (Everybody, LayerRights.Features),
                (Planning, LayerRights.Map)
            ),
            "nobody" => full.WithAccess("lakes"),
            "only for WFS, but public" => full.WithAccess("lakes", (Everybody, LayerRights.All)),
            _ => full.WithAccess("lakes", (Planning, LayerRights.All), (Surveyors, LayerRights.Features)),
        };
        full = reason.StartsWith("only for WFS", StringComparison.Ordinal)
            ? full.Change("lakes", layer => layer with { Services = LayerServices.Wfs })
            : full;
        // The ponds are public and cannot be drawn now.
        return reason.StartsWith("lost", StringComparison.Ordinal)
            ? full.Without(["lakes", "ponds"], extentKnown: !reason.EndsWith("extent", StringComparison.Ordinal))
            : full.Without(["ponds"]);
    }

    /// <summary>Both servers give this answer, to HEAD without the body, and nothing is drawn.</summary>
    private static async Task<string> SameAsync(TestServer there, TestServer gone, string query, string? client)
    {
        var answer = await there.TranscriptAsync(query, client);
        var expected = await gone.TranscriptAsync(query, client);
        Assert.True(
            expected == answer,
            $"{query}\nfor {client ?? "nobody"}, without the layer:\n{expected}\n\nwith it:\n{answer}"
        );
        Assert.Equal(StartOf(expected), await gone.TranscriptAsync(query, client, head: true));
        Assert.Equal(StartOf(expected), await there.TranscriptAsync(query, client, head: true));
        Assert.Null(there.Renderer.Last);
        return answer;
    }

    private static (TestServer There, TestServer Gone) Start(string reason)
    {
        var (there, gone) = (TestServer.Start(), TestServer.Start());
        there.Snapshots.Current = Hidden(reason);
        gone.Snapshots.Current = Hidden(reason).Never("lakes");
        return (there, gone);
    }

    /// <summary>One allowed and one hidden layer in both orders, repeated, with styles, beside one that is lost.</summary>
    [Theory]
    [MemberData(nameof(Reasons))]
    public async Task A_hidden_layer_answers_like_one_that_does_not_exist(string reason)
    {
        (string Layers, string Styles)[] maps =
        [
            ("lakes", ""),
            ("lakes", "default"),
            ("lakes", "depth"),
            ("lakes", "nosuch"),
            ("lakes,lakes", "depth,nosuch"),
            ("parcels,lakes", ""),
            ("lakes,parcels", ""),
            ("parcels,lakes", "outline,depth"),
            ("lakes,parcels", "nosuch,outline"),
            ("parcels,lakes,parcels,lakes", ",,,nosuch"),
            ("ponds,lakes", ""),
            ("lakes,ponds", ",second"),
        ];
        var (there, gone) = Start(reason);
        await using var _ = there;
        await using var __ = gone;
        foreach (var version in Versions)
        {
            foreach (var (layers, styles) in maps)
            {
                var query = Map(version, layers, styles);
                Assert.StartsWith("401 ", await SameAsync(there, gone, query, null));

                var known = await SameAsync(there, gone, query, Surveyors);
                Assert.StartsWith("200 ", known);
                // The text that an unknown layer had before there were rights.
                Assert.Contains(
                    "code=\"LayerNotDefined\">LAYERS contains 'lakes', which is not a layer of this service. "
                        + "Use the names listed by GetCapabilities; upper and lower case matter.<",
                    known
                );
            }
        }
    }

    /// <summary>Names match by their exact characters after one decoding. The last one has the Kelvin sign for a k.</summary>
    [Theory]
    [InlineData("Lakes"), InlineData("LAKES"), InlineData("%6Cakes"), InlineData("l%61kes%2Cparcels")]
    [InlineData("parcels%2clakes"), InlineData("%256Cakes"), InlineData("lakes%20"), InlineData("+lakes")]
    [InlineData("lakes%00"), InlineData("lakes,"), InlineData(",lakes"), InlineData("%22lakes%22")]
    [InlineData("lakes&layers=lakes"), InlineData("la%E2%84%AAes")]
    public async Task Another_spelling_of_the_name_does_not_help(string layers)
    {
        var (there, gone) = Start("of another");
        await using var _ = there;
        await using var __ = gone;
        foreach (var version in Versions)
        {
            Assert.StartsWith("401 ", await SameAsync(there, gone, Map(version, layers), null));
            Assert.Contains("\"LayerNotDefined\"", await SameAsync(there, gone, Map(version, layers), Surveyors));
        }
    }

    /// <summary>Other mistakes in the same request do not tell the two apart either, whichever is reported.</summary>
    [Fact]
    public async Task Random_requests_never_tell_a_hidden_layer_from_a_missing_one()
    {
        string[] names = ["lakes", "lakes", "lakes", "parcels", "ponds", "offices", "roads", "nosuch", "Lakes", ""];
        string[] styles = ["", "", "default", "depth", "outline", "nosuch"];
        string[] changes =
        [
            "A=1",
            "A=1",
            "A=1",
            "BBOX=5,0,5,1",
            "BBOX=",
            "WIDTH=0",
            "{CRS}=EPSG:9",
            "{CRS}=",
            "FORMAT=image/jpeg",
            "VERSION=",
            "VERSION=1.1.0",
            "STYLES=,,,,,,,",
            "LAYERS=lakes",
            "BGCOLOR=red",
            "TRANSPARENT=maybe",
            "SERVICE=WFS",
            "REQUEST=GetFeatureInfo&QUERY_LAYERS=lakes",
            "EXCEPTIONS=BLANK",
        ];
        var random = new Random(20261214);
        foreach (var reason in new[] { "of another", "lost" })
        {
            var (there, gone) = Start(reason);
            await using var _ = there;
            await using var __ = gone;
            for (var i = 0; i < 1_000; i++)
            {
                var count = random.Next(1, 5);
                // A lake is always among them, or the two servers would draw a map.
                string[] layers = [.. random.GetItems(names, count), "lakes"];
                random.Shuffle(layers);
                var query = Map(
                    Versions[i % 2],
                    string.Join(',', layers),
                    string.Join(',', random.GetItems(styles, random.Next(8) == 0 ? count : count + 1)),
                    random.GetItems(changes, 1)[0]
                );
                await SameAsync(there, gone, query, random.Next(2) == 0 ? null : Surveyors);
            }
        }
    }

    /// <summary>The other side: who has the right gets the map, the wrong style and the reason of an outage.</summary>
    [Fact]
    public async Task Who_may_see_the_layer_is_told_everything_about_it()
    {
        await using var server = TestServer.Start();
        foreach (var version in Versions)
        {
            server.Snapshots.Current = Hidden("of another");
            foreach (var layers in new[] { "parcels,lakes", "parcels,%6Cakes" })
            {
                server.Renderer.Last = null;
                Assert.StartsWith("200 ", await server.TranscriptAsync(Map(version, layers), Planning));
                Assert.Equal(["parcels", "lakes"], server.Renderer.Last!.Layers.Select(l => l.Layer.Definition.Name));
            }
            server.Renderer.Last = null;
            Assert.Contains("\"StyleNotDefined\"", await server.TranscriptAsync(Map(version, "lakes", "x"), Planning));

            server.Snapshots.Current = Hidden("lost");
            var lost = await server.TranscriptAsync(Map(version, "lakes"), Planning);
            Assert.StartsWith("503 ", lost);
            Assert.Contains(Silent, lost);
            Assert.Null(server.Renderer.Last);
        }
    }

    /// <summary>A client has what everybody has, and its own on top. The right to take features never draws a map.</summary>
    [Theory]
    [InlineData(LayerRights.Map, LayerRights.None, true, true)]
    [InlineData(LayerRights.All, LayerRights.None, true, true)]
    [InlineData(LayerRights.None, LayerRights.Map, false, true)]
    [InlineData(LayerRights.None, LayerRights.All, false, true)]
    [InlineData(LayerRights.Features, LayerRights.Map, false, true)]
    [InlineData(LayerRights.Map, LayerRights.Features, true, true)]
    [InlineData(LayerRights.None, LayerRights.Features, false, false)]
    [InlineData(LayerRights.Features, LayerRights.None, false, false)]
    [InlineData(LayerRights.Features, LayerRights.Features, false, false)]
    [InlineData(LayerRights.None, LayerRights.None, false, false)]
    public async Task Only_the_right_to_the_map_draws_it(LayerRights all, LayerRights own, bool nobody, bool client)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full()
            .WithClients(Planning, Surveyors)
            .WithAccess("lakes", (Everybody, all), (Planning, own), (Surveyors, LayerRights.Features));
        foreach (var version in Versions)
        {
            foreach (var (who, may) in new[] { (null, nobody), (Planning, client), (Surveyors, nobody) })
            {
                server.Renderer.Last = null;
                var answer = await server.TranscriptAsync(Map(version, "lakes"), who);
                Assert.Equal(may, server.Renderer.Last is not null);
                Assert.Equal(may, answer.Contains("Content-Type: image/png\n", StringComparison.Ordinal));
            }
        }
    }
}
