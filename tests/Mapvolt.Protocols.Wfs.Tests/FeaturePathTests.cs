using System.Text.Json;
using System.Xml.Linq;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.TypeRights;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Rights are given per layer: the map, the features, or both. Fewer rows or columns for somebody are a second layer
/// with filter and properties. So who has the map only gets no feature by any way, and the second layer gives no more
/// than its own rows and columns. Sorting and ids are refused for everybody today, see the tests of refusals.
/// </summary>
public sealed class FeaturePathTests
{
    private static readonly Compare _open = new("name", CompareOperator.Equal, "open");

    /// <summary>The lakes give their map to everybody and their features to planning only.</summary>
    private static Snapshot MapOnly() =>
        Full()
            .WithClients(Planning, Surveyors)
            .WithAccess("lakes", (Everybody, LayerRights.Map), (Planning, LayerRights.Features));

    /// <summary>Every address that an answer to planning holds: pages before and after, the first page, and the schema.</summary>
    private static async Task<List<string>> LinksAsync(TestServer server)
    {
        var links = new List<string>();
        foreach (var more in new[] { "&COUNT=2", "&COUNT=2&STARTINDEX=2", "&COUNT=2&RESULTTYPE=hits", "&key=mvk1_x" })
        {
            var page = XElement.Parse(Body(await server.TranscriptAsync(Features("lakes", more), Planning)));
            links.AddRange(new[] { "next", "previous" }.Select(name => page.Attribute(name)?.Value).OfType<string>());
            var schema = page.Attribute(XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance") + "schemaLocation");
            links.AddRange(schema!.Value.Split(' ').Where(link => link.Contains("/wfs?", StringComparison.Ordinal)));
        }
        var json = Body(
            await server.TranscriptAsync(Features("lakes", "&COUNT=2&OUTPUTFORMAT=application/json"), Planning)
        );
        foreach (var link in JsonDocument.Parse(json).RootElement.GetProperty("links").EnumerateArray())
        {
            links.Add(link.GetProperty("href").GetString()!);
        }
        Assert.True(links.Count >= 9, string.Join('\n', links));
        Assert.DoesNotContain(links, link => link.Contains("key=", StringComparison.OrdinalIgnoreCase));
        return [.. links.Select(link => link[(link.IndexOf("/wfs?", StringComparison.Ordinal) + 5)..])];
    }

    private static string Body(string transcript) =>
        transcript[(transcript.IndexOf("\n\n", StringComparison.Ordinal) + 2)..];

    [Fact]
    public async Task Who_has_the_map_only_follows_no_link_to_features()
    {
        await using var there = TestServer.Start();
        await using var gone = TestServer.Start();
        there.Source.Rows = FakeFeatures.Numbered(7);
        there.Snapshots.Current = MapOnly();
        gone.Snapshots.Current = MapOnly().Never("lakes");
        var links = await LinksAsync(there);
        there.Source.Queries.Clear();
        foreach (var link in links)
        {
            foreach (var client in new[] { null, Surveyors })
            {
                var answer = await there.TranscriptAsync(link, client);
                Assert.Equal(await gone.TranscriptAsync(link, client), answer);
                Assert.Equal(client is null ? "401" : "400", StatusOf(answer));
            }
        }
        Assert.Empty(there.Source.Queries);
    }

    /// <summary>
    /// The lakes are for planning. Everybody else reads a second layer of the same table: some rows, two columns. The
    /// error for a column outside its list is that of a column that the table does not have.
    /// </summary>
    [Fact]
    public async Task A_second_layer_gives_no_more_than_its_rows_and_columns()
    {
        Snapshot Of(params AttributeColumn[] columns)
        {
            var lakes = Full().Layers["lakes"].Table(columns);
            var open = lakes with
            {
                Definition = lakes.Definition with
                {
                    Name = "open",
                    Filter = _open,
                    Properties = ["id", "name"],
                    Access = Access((Everybody, LayerRights.Features)),
                },
            };
            return Samples
                .Snapshot(null, lakes, open)
                .WithClients(Planning)
                .WithAccess("lakes", (Planning, LayerRights.All));
        }
        AttributeColumn[] two = [new("id", AttributeType.Int32), new("name", AttributeType.Text)];
        await using var there = TestServer.Start();
        await using var gone = TestServer.Start();
        there.Snapshots.Current = Of([.. two, new("owner", AttributeType.Text)]);
        gone.Snapshots.Current = Of(two);
        there.Source.Rows = FakeFeatures.Numbered(5);

        foreach (var more in new[] { "&PROPERTYNAME=owner", Equal("owner", "x"), "&PROPERTYNAME=id,owner" })
        {
            var answer = await there.TranscriptAsync(Features("open", more));
            Assert.Equal(await gone.TranscriptAsync(Features("open", more)), answer);
            Assert.Equal("400", StatusOf(answer));
        }
        Assert.Equal("401", StatusOf(await there.TranscriptAsync(Features("lakes"))));
        Assert.Empty(there.Source.Queries);

        string[] reads = ["", "&RESULTTYPE=hits", "&COUNT=2&STARTINDEX=2", Equal("id", "1"), "&BBOX=1,2,3,4"];
        foreach (var more in reads)
        {
            var answer = await there.TranscriptAsync(Features("open", more + "&COUNT=2"));
            Assert.Equal("200", StatusOf(answer));
            Assert.DoesNotContain("owner", answer, StringComparison.Ordinal);
            // The next page is of the same layer, so it is read with the same filter.
            if (XElement.Parse(Body(answer)).Attribute("next")?.Value is { } next)
            {
                Assert.Contains("TYPENAMES=open&", next, StringComparison.Ordinal);
                await there.TranscriptAsync(next[(next.IndexOf("/wfs?", StringComparison.Ordinal) + 5)..]);
            }
        }
        Assert.True(there.Source.Queries.Count > reads.Length);
        Assert.All(there.Source.Queries, query =>
        {
            Assert.Equal(("open", _open), (query.Layer.Definition.Name, query.Layer.Definition.Filter));
            Assert.DoesNotContain("owner", query.Columns.IsDefault ? [] : query.Columns);
        });
    }
}
