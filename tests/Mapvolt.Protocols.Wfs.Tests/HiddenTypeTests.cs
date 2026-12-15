using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.TypeRights;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// A type that somebody may not take answers like a type that does not exist: equal status, headers and body. The text
/// quotes the name, so the same request goes to two servers, and only one of them has the layer.
/// </summary>
public sealed class HiddenTypeTests
{
    private const string Unknown =
        "', which is not a layer of this service. Use the names listed by GetCapabilities; upper and lower case matter.<";

    /// <summary>WFS gives the lakes neither to <see cref="Surveyors"/> nor to anybody without a key.</summary>
    public static TheoryData<string> Reasons =>
        [
            "of another",
            "map only",
            "nobody",
            "only for WMS",
            "only for WMS, but public",
            "away",
            "away without its extent",
            "away, map only",
        ];

    /// <summary>Requests that name the lakes, and whether they are judged by that name.</summary>
    private static readonly (string Query, bool ByName)[] _requests =
    [
        (Describe("lakes"), true),
        (Describe("mapvolt:lakes"), true),
        (Describe("parcels,lakes"), true),
        (Describe("lakes,parcels"), true),
        (Describe("ponds,lakes"), true), // the ponds are public and away
        (Describe("lakes,nosuch"), true),
        (Describe("lakes") + "&OUTPUTFORMAT=text/plain", true),
        (Describe(), false),
        (GetCapabilities, false),
        (Features("lakes"), true),
        (Features("mapvolt:lakes"), true),
        (Features("lakes,mapvolt:lakes"), true),
        (Features("lakes", "&RESULTTYPE=hits"), true),
        (Features("lakes", "&COUNT=1&STARTINDEX=1"), true),
        (Features("lakes", "&OUTPUTFORMAT=application/json"), true),
        (Features("lakes", Equal("name", "x")), true),
        (Features("lakes", Equal("id", "1")), true),
        (Features("lakes", "&PROPERTYNAME=name"), true),
        (Features("lakes", "&BBOX=1,2,3,4"), true),
        (Features("lakes", "&SRSNAME=EPSG:4326"), true),
        (Features("lakes", "&COUNT=x"), true),
        (Features("lakes,parcels"), false), // one type per request, found before a name is read
    ];

    private static Snapshot Hidden(string reason)
    {
        var full = Full().WithClients(Planning, Surveyors).WithAccess("roads", (Surveyors, LayerRights.Features));
        full = reason switch
        {
            "map only" or "away, map only" => full.WithAccess(
                "lakes",
                (Everybody, LayerRights.Map),
                (Planning, LayerRights.Features)
            ),
            "nobody" => full.WithAccess("lakes"),
            "only for WMS, but public" => full.WithAccess("lakes", (Everybody, LayerRights.All)),
            _ => full.WithAccess("lakes", (Planning, LayerRights.All), (Surveyors, LayerRights.Map)),
        };
        full = reason.StartsWith("only for WMS", StringComparison.Ordinal)
            ? full.Change("lakes", layer => layer with { Services = LayerServices.Wms })
            : full;
        // The ponds are public and cannot be read now.
        return reason.StartsWith("away", StringComparison.Ordinal)
            ? full.Without(["lakes", "ponds"], extentKnown: !reason.EndsWith("extent", StringComparison.Ordinal))
            : full.Without(["ponds"]);
    }

    private static (TestServer There, TestServer Gone) Start(string reason)
    {
        var (there, gone) = (TestServer.Start(), TestServer.Start());
        there.Snapshots.Current = Hidden(reason);
        gone.Snapshots.Current = Hidden(reason).Never("lakes");
        return (there, gone);
    }

    /// <summary>Both servers give this answer, to HEAD without the body, and no source is read.</summary>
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
        Assert.Empty(there.Source.Queries);
        return answer;
    }

    [Theory]
    [MemberData(nameof(Reasons))]
    public async Task A_hidden_type_answers_like_one_that_does_not_exist(string reason)
    {
        var (there, gone) = Start(reason);
        await using var _ = there;
        await using var __ = gone;
        foreach (var (query, byName) in _requests)
        {
            var nobody = await SameAsync(there, gone, query, null);
            var known = await SameAsync(there, gone, query, Surveyors);
            if (byName)
            {
                Assert.True(StatusOf(nobody) == "401", $"{query}\n{nobody}");
                Assert.True(StatusOf(known) == "400", $"{query}\n{known}");
                // The text that an unknown type had before there were rights.
                Assert.Contains("locator=\"typenames\"><ows:ExceptionText>TYPENAMES contains '", known);
                Assert.Contains(Unknown, known);
            }
        }
    }

    /// <summary>
    /// Names match by their exact characters after one decoding. The last one has the Kelvin sign for a k. Two names, or
    /// two values of TYPENAMES, are refused before a name is judged, so only the answers are compared.
    /// </summary>
    [Theory]
    [InlineData("Lakes"), InlineData("LAKES"), InlineData("%6Cakes"), InlineData("l%61kes%2Cparcels")]
    [InlineData("MAPVOLT:lakes"), InlineData("mapvolt%3Alakes"), InlineData("mapvolt:mapvolt:lakes")]
    [InlineData("city:lakes"), InlineData("lakes%20"), InlineData("+lakes"), InlineData("lakes%00")]
    [InlineData("lakes,"), InlineData(",lakes"), InlineData("%22lakes%22"), InlineData("%256Cakes")]
    [InlineData("lakes&TYPENAME=lakes"), InlineData("lakes&typeNames=mapvolt:lakes"), InlineData("la%E2%84%AAes")]
    public async Task Another_spelling_of_the_name_does_not_help(string names)
    {
        var (there, gone) = Start("of another");
        await using var _ = there;
        await using var __ = gone;
        foreach (var query in new[] { Describe(names), Features(names), Features(names, "&RESULTTYPE=hits") })
        {
            Assert.NotEqual("200", StatusOf(await SameAsync(there, gone, query, null)));
            Assert.NotEqual("200", StatusOf(await SameAsync(there, gone, query, Surveyors)));
        }
    }

    /// <summary>Other mistakes in the same request do not tell the two apart either, whichever is reported.</summary>
    [Fact]
    public async Task Random_requests_never_tell_a_hidden_type_from_a_missing_one()
    {
        string[] names = ["lakes", "lakes", "mapvolt:lakes", "parcels", "ponds", "offices", "roads", "nosuch", ""];
        string[] changes =
        [
            "A=1",
            "A=1",
            "COUNT=0",
            "COUNT=x",
            "STARTINDEX=5",
            "RESULTTYPE=hits",
            "OUTPUTFORMAT=application/json",
            "OUTPUTFORMAT=text/plain",
            "SRSNAME=EPSG:9",
            "BBOX=1,2",
            "BBOX=1,2,3,4&" + Equal("id", "1")[1..],
            Equal("name", "x")[1..],
            "PROPERTYNAME=name",
            "PROPERTYNAME=nosuch",
            "SORTBY=name",
            "RESOURCEID=lakes.1",
            "VERSION=1.1.0",
            "SERVICE=WMS",
            "REQUEST=Transaction",
            "REQUEST=GetPropertyValue",
        ];
        string[] operations = ["DescribeFeatureType", "GetFeature", "GetFeature", "GetCapabilities"];
        var random = new Random(20261215);
        foreach (var reason in new[] { "of another", "away" })
        {
            var (there, gone) = Start(reason);
            await using var _ = there;
            await using var __ = gone;
            for (var i = 0; i < 600; i++)
            {
                // A lake is always among them, or the two servers would read features.
                string[] types = [.. random.GetItems(names, random.Next(0, 3)), "lakes"];
                random.Shuffle(types);
                var query =
                    $"SERVICE=WFS&VERSION=2.0.0&REQUEST={random.GetItems(operations, 1)[0]}"
                    + $"&TYPENAMES={string.Join(',', types)}&{random.GetItems(changes, 1)[0]}";
                await SameAsync(there, gone, query, random.Next(2) == 0 ? null : Surveyors);
            }
        }
    }

    /// <summary>The other side: who may take the features gets them, the schema and the reason of an outage.</summary>
    [Fact]
    public async Task Who_may_take_the_features_is_told_everything_about_the_type()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Hidden("of another");
        Assert.Contains(">mapvolt:lakes</", await server.TranscriptAsync(GetCapabilities, Planning));
        Assert.Contains("name=\"lakes\"", await server.TranscriptAsync(Describe("lakes"), Planning));
        Assert.Equal("200", StatusOf(await server.TranscriptAsync(Features("lakes"), Planning)));
        Assert.Equal(
            "200",
            StatusOf(await server.TranscriptAsync(Features("mapvolt:lakes", "&RESULTTYPE=hits"), Planning))
        );
        Assert.Equal(["lakes", "lakes"], server.Source.Queries.Select(query => query.Layer.Definition.Name));

        server.Snapshots.Current = Hidden("away");
        var away = await server.TranscriptAsync(Features("lakes"), Planning);
        Assert.Equal("503", StatusOf(away));
        Assert.Contains("Layer lakes cannot be read now.", away);
        Assert.Equal(2, server.Source.Queries.Count);
    }

    /// <summary>A client has what everybody has, and its own on top. The right to the map never gives features.</summary>
    [Theory]
    [InlineData(LayerRights.Features, LayerRights.None, true, true)]
    [InlineData(LayerRights.All, LayerRights.None, true, true)]
    [InlineData(LayerRights.None, LayerRights.Features, false, true)]
    [InlineData(LayerRights.None, LayerRights.All, false, true)]
    [InlineData(LayerRights.Map, LayerRights.Features, false, true)]
    [InlineData(LayerRights.Features, LayerRights.Map, true, true)]
    [InlineData(LayerRights.None, LayerRights.Map, false, false)]
    [InlineData(LayerRights.Map, LayerRights.None, false, false)]
    [InlineData(LayerRights.Map, LayerRights.Map, false, false)]
    [InlineData(LayerRights.None, LayerRights.None, false, false)]
    public async Task Only_the_right_to_features_gives_them(LayerRights all, LayerRights own, bool nobody, bool client)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Full()
            .WithClients(Planning, Surveyors)
            .WithAccess("lakes", (Everybody, all), (Planning, own), (Surveyors, LayerRights.Map));
        foreach (var (who, may) in new[] { (null, nobody), (Planning, client), (Surveyors, nobody) })
        {
            server.Source.Queries.Clear();
            var listed = await server.TranscriptAsync(GetCapabilities, who);
            var schema = await server.TranscriptAsync(Describe(), who);
            var page = await server.TranscriptAsync(Features("lakes"), who);
            var hits = await server.TranscriptAsync(Features("lakes", "&RESULTTYPE=hits"), who);
            Assert.Equal(may, listed.Contains(">mapvolt:lakes</", StringComparison.Ordinal));
            Assert.Equal(may, schema.Contains("name=\"lakes\"", StringComparison.Ordinal));
            Assert.Equal(
                may ? "200"
                    : who is null ? "401"
                    : "400",
                StatusOf(page)
            );
            Assert.Equal(
                may ? "200"
                    : who is null ? "401"
                    : "400",
                StatusOf(hits)
            );
            Assert.Equal(may ? 2 : 0, server.Source.Queries.Count);
        }
    }
}
