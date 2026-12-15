using System.Text.Json;
using System.Xml.Linq;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>What the head of a page and its values say, beyond the first page and beyond one column.</summary>
public sealed class PageValueTests
{
    private static readonly XNamespace _features = "urn:mapvolt:features";

    /// <summary>The last page knows the number: its start and what it returns (wfs-5-7, Head).</summary>
    [Theory]
    [InlineData("&COUNT=2&STARTINDEX=2", "1", "3")]
    [InlineData("&COUNT=1&STARTINDEX=2", "1", "3")]
    [InlineData("&COUNT=2&STARTINDEX=1", "2", "3")]
    [InlineData("&COUNT=2", "2", "unknown")]
    [InlineData("&STARTINDEX=7", "0", "unknown")]
    public async Task The_last_page_counts_from_its_start(string more, string returned, string matched)
    {
        await using var server = Start(rows: 3);

        var page = await PageAsync(server, Get + more);
        var json = JsonDocument.Parse(
            await AnswerAsync(server, Get + more + "&OUTPUTFORMAT=json", OutputFormats.GeoJson)
        );

        Assert.Equal(
            (returned, matched),
            (page.Attribute("numberReturned")?.Value, page.Attribute("numberMatched")?.Value)
        );
        Assert.Equal(
            matched == "unknown" ? null : matched,
            json.RootElement.TryGetProperty("numberMatched", out var number) ? number.ToString() : null
        );
    }

    /// <summary>Hits from a start at or beyond the number: there is no page to lead to.</summary>
    [Theory]
    [InlineData("&STARTINDEX=2", true)]
    [InlineData("&STARTINDEX=3", false)]
    [InlineData("&STARTINDEX=9", false)]
    public async Task Hits_lead_on_only_while_features_are_left(string more, bool hasNext)
    {
        await using var server = Start(rows: 3);

        var hits = await PageAsync(server, Get + "&RESULTTYPE=hits" + more);

        Assert.Equal(hasNext, hits.Attribute("next") is not null);
    }

    /// <summary>Each value stands under its own name, whatever order PROPERTYNAME has.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("&PROPERTYNAME=kind,ad,floors")]
    [InlineData("&PROPERTYNAME=floors,ad,kind")]
    public async Task Values_stand_under_their_names(string more)
    {
        await using var server = Start(rows: 0);
        server.Source.Rows =
        [
            new()
            {
                ["id"] = "1",
                ["ad"] = "a1",
                ["kind"] = "k1",
                ["floors"] = "7",
            },
            new()
            {
                ["id"] = "2",
                ["ad"] = "a2",
                ["kind"] = "k2",
                ["floors"] = "8",
            },
        ];

        var page = await PageAsync(server, Get + more);
        var json = JsonDocument.Parse(
            await AnswerAsync(server, Get + more + "&OUTPUTFORMAT=json&COUNT=5", OutputFormats.GeoJson)
        );

        var first = page.Descendants(_features + "parcels").First();
        Assert.Equal(
            ("a1", "k1", "7"),
            (
                first.Element(_features + "ad")?.Value,
                first.Element(_features + "kind")?.Value,
                first.Element(_features + "floors")?.Value
            )
        );
        var properties = json.RootElement.GetProperty("features")[1].GetProperty("properties");
        Assert.Equal(
            ("a2", "k2", 8),
            (
                properties.GetProperty("ad").GetString(),
                properties.GetProperty("kind").GetString(),
                properties.GetProperty("floors").GetInt32()
            )
        );
    }
}
