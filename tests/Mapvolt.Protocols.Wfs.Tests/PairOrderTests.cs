using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Test 26 for every pair of mistakes: the earlier step wins, whatever the order in the query.</summary>
public sealed class PairOrderTests
{
    private static readonly string _valid = Uri.EscapeDataString(
        Filters.Wrap(Filters.Compare("PropertyIsEqualTo", "id", "1"))
    );

    /// <summary>In the order of the design: fragment, the parameters it uses, status, locator.</summary>
    private static readonly (string Fragment, string[] Uses, int Status, string? Locator)[] _mistakes =
    [
        ("x=" + new string('a', 33_000), ["X"], 400, null),
        ("VERSION=2.0.2", ["VERSION"], 400, "version"), // with VERSION=2.0.0 of the base: two values
        ("SERVICE=WMS", ["SERVICE"], 400, "service"),
        ("SORTBY=ad", ["SORTBY"], 400, "SORTBY"),
        ("TYPENAMES=nothing", ["TYPENAMES"], 400, "typenames"),
        ("OUTPUTFORMAT=x", ["OUTPUTFORMAT"], 400, "outputformat"),
        ("RESULTTYPE=x", ["RESULTTYPE"], 400, "resulttype"),
        ("COUNT=x", ["COUNT"], 400, "count"),
        ("STARTINDEX=x", ["STARTINDEX"], 400, "startindex"),
        ($"FILTER={_valid}&BBOX=1,2,3,4", ["FILTER", "BBOX"], 400, "filter"),
        ("BBOX=3,2,1,4", ["BBOX"], 400, "bbox"),
        ("away", [], 503, null),
        ("SRSNAME=EPSG:9999", ["SRSNAME"], 400, "srsName"),
        ("PROPERTYNAME=nothing", ["PROPERTYNAME"], 400, "propertyname"),
        ("BBOX=1,2,3,4,EPSG:9999", ["BBOX"], 400, "bbox"),
        ("FILTER=%3Cx", ["FILTER"], 400, "filter"),
    ];

    [Fact]
    public async Task The_earlier_step_wins_for_every_pair()
    {
        await using var server = Start();
        var wrong = new List<string>();
        for (var i = 0; i < _mistakes.Length; i++)
        {
            for (var j = i + 1; j < _mistakes.Length; j++)
            {
                var (a, b) = (_mistakes[i], _mistakes[j]);
                if (a.Uses.Intersect(b.Uses).Any())
                {
                    continue;
                }
                foreach (var order in new[] { new[] { b, a }, new[] { a, b } })
                {
                    var parts = new List<string>
                    {
                        "SERVICE=WFS",
                        "VERSION=2.0.0",
                        "REQUEST=GetFeature",
                        "TYPENAMES=parcels",
                    };
                    var away = false;
                    foreach (var m in order)
                    {
                        if (m.Fragment == "away")
                        {
                            away = true;
                            continue;
                        }
                        if (m.Uses is ["SERVICE"] or ["TYPENAMES"])
                        {
                            parts.RemoveAll(p => p.StartsWith(m.Uses[0] + "=", StringComparison.Ordinal));
                        }
                        parts.Insert(0, m.Fragment);
                    }
                    server.Snapshots.Current = away ? Filters.Document.Without(["parcels"]) : Filters.Document;
                    var query = string.Join('&', parts);
                    using var response = await server.GetAsync(query);
                    var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                    var locator = System.Text.RegularExpressions.Regex.Match(body, "locator=\"([^\"]*)\"");
                    var got = ((int)response.StatusCode, locator.Success ? locator.Groups[1].Value : null);
                    var both =
                        query.Contains("FILTER=", StringComparison.Ordinal)
                        && query.Contains("BBOX=", StringComparison.Ordinal);
                    var expected = both && i > 9 ? _mistakes[9] : a;
                    if (got != (expected.Status, expected.Locator))
                    {
                        wrong.Add(
                            $"{i}+{j}: expected {expected.Status} {expected.Locator}, got {got.Item1} {got.Item2} for {query[..Math.Min(query.Length, 120)]}"
                        );
                    }
                }
            }
        }
        Assert.Empty(server.Source.Queries);
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }
}
