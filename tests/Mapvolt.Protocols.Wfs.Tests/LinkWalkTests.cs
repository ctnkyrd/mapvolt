using System.Text.RegularExpressions;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Next to the end and previous back to 0 give every row once, for any count, start and number of rows.</summary>
public sealed class LinkWalkTests
{
    [Fact]
    public async Task Links_lead_to_the_end_and_back()
    {
        await using var server = Start();
        var random = new Random(5);
        for (var round = 0; round < 150; round++)
        {
            var (rows, count, start) = (random.Next(0, 14), random.Next(1, 6), random.Next(0, 16));
            server.Source.Rows = FakeFeatures.Numbered(rows);
            var json = random.Next(2) == 0;
            var query =
                $"{Get}&STARTINDEX={start}&foo=a%26b&COUNT={count}"
                + (json ? "&OUTPUTFORMAT=application/geo%2Bjson" : "");
            var seen = new List<string>();
            string? next = query;
            string last = query;
            var pages = 0;
            while (next is not null)
            {
                Assert.True(++pages < 40, $"no end: {next}");
                last = next;
                var body = await AnswerAsync(server, next, json ? OutputFormats.GeoJson : OutputFormats.Gml);
                seen.AddRange(Ids(body, json));
                next = Link(body, "next", json)?[WfsAddress.Length..];
            }
            var expected = Enumerable.Range(0, rows).Skip(start).ToList();
            Assert.Equal(expected.Count, seen.Count);
            Assert.Equal(seen.Count, seen.Distinct().Count());
            if (json)
            {
                continue;
            }
            var back = Ids(await AnswerAsync(server, last), false).ToList();
            var previous = Link(await AnswerAsync(server, last), "previous", false)?[WfsAddress.Length..];
            while (previous is not null)
            {
                Assert.True(++pages < 80, $"no start: {previous}");
                var body = await AnswerAsync(server, previous);
                back.AddRange(Ids(body, false));
                previous = Link(body, "previous", false)?[WfsAddress.Length..];
            }
            var lastStart = long.Parse(Regex.Match(last, "STARTINDEX=([0-9]+)").Groups[1].Value);
            Assert.Equal(back.Count, back.Distinct().Count());
            Assert.Equal((int)Math.Min(rows, lastStart + count), back.Count);
        }
        server.AssertIdle();
    }

    private static IEnumerable<string> Ids(string body, bool json) =>
        Regex
            .Matches(body, json ? "\"id\":\"(parcels\\.[0-9]+)\"" : "gml:id=\"(parcels\\.[0-9]+)\"")
            .Select(m => m.Groups[1].Value);

    private static string? Link(string body, string rel, bool json)
    {
        var match = json
            ? Regex.Match(body, $"\"rel\":\"{rel}\"[^}}]*\"href\":\"([^\"]*)\"")
            : Regex.Match(body, $" {rel}=\"([^\"]*)\"");
        return match.Success ? System.Net.WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }
}
