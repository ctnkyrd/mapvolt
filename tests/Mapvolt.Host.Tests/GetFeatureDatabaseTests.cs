using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.WfsOverDatabase;

namespace Mapvolt.Host.Tests;

/// <summary>
/// GetFeature with the real source, Engine and handler against PostGIS: tests 22, 24 and 25 of part 10 here, 27 and 31
/// in the second part. The expected rows come from PostgreSQL itself or from the specification, never from the server.
/// </summary>
public sealed partial class GetFeatureDatabaseTests(WfsDatabase database) : IClassFixture<WfsDatabase>
{
    private static readonly XNamespace _wfs = "http://www.opengis.net/wfs/2.0";
    private static readonly XNamespace _gml = "http://www.opengis.net/gml/3.2";
    private static readonly XNamespace _ows = "http://www.opengis.net/ows/1.1";

    private readonly WfsDatabase _database = database;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Q(string layer, string more = "") =>
        $"SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:{layer}{more}";

    private static string Fes(string inner) =>
        "&FILTER="
        + Uri.EscapeDataString(
            $"<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\">{inner}</fes:Filter>"
        );

    private static string Envelope(string corners, string? srs = null)
    {
        var n = corners.Split(',');
        var name = srs is null ? "" : $" srsName=\"{srs}\"";
        return $"<fes:BBOX><gml:Envelope{name}><gml:lowerCorner>{n[0]} {n[1]}</gml:lowerCorner>"
            + $"<gml:upperCorner>{n[2]} {n[3]}</gml:upperCorner></gml:Envelope></fes:BBOX>";
    }

    private static string Equal(string column, string value) =>
        $"<fes:PropertyIsEqualTo><fes:ValueReference>{column}</fes:ValueReference><fes:Literal>{value}</fes:Literal></fes:PropertyIsEqualTo>";

    private static async Task<XElement> PageAsync(WfsOverDatabase server, string query)
    {
        var (status, body, response) = await server.GetAsync(query);
        using (response)
        {
            Assert.True(status == 200, $"{status} for {query}\n{body}");
            return XElement.Parse(body);
        }
    }

    private static List<long> Ids(XElement page) =>
        [
            .. page.Elements(_wfs + "member")
                .Select(member => member.Elements().Single().Attribute(_gml + "id")!.Value)
                .Select(id =>
                    long.Parse(id[(id.IndexOf('.', StringComparison.Ordinal) + 1)..], CultureInfo.InvariantCulture)
                ),
        ];

    /// <summary>Every key, page by page through next. Each page is at most 10,000.</summary>
    private static async Task<(List<long> Ids, List<List<long>> Pages)> FollowAsync(
        WfsOverDatabase server,
        string query
    )
    {
        var pages = new List<List<long>>();
        string? next = query + "&COUNT=10000";
        while (next is not null)
        {
            Assert.True(pages.Count < 10, "next does not end");
            var page = await PageAsync(server, next);
            pages.Add(Ids(page));
            next = page.Attribute("next")?.Value is { } link ? Strip(link) : null;
        }
        return ([.. pages.SelectMany(p => p)], pages);
    }

    private static string Strip(string link)
    {
        Assert.StartsWith(Address + "/wfs?", link, StringComparison.Ordinal);
        return link[(Address.Length + "/wfs?".Length)..];
    }

    private static async Task<long> HitsAsync(WfsOverDatabase server, string query, bool json)
    {
        var (status, body, response) = await server.GetAsync(
            query + "&RESULTTYPE=hits" + (json ? "&OUTPUTFORMAT=application/geo%2Bjson" : "")
        );
        using (response)
        {
            Assert.True(status == 200, $"{status} for hits {query}\n{body}");
            return json
                ? JsonDocument.Parse(body).RootElement.GetProperty("numberMatched").GetInt64()
                : long.Parse(XElement.Parse(body).Attribute("numberMatched")!.Value, CultureInfo.InvariantCulture);
        }
    }

    // ---- 24 ----

    [Fact]
    public async Task Pages_by_startindex_and_by_next_give_each_key_once()
    {
        await using var server = await StartAsync(Layer("many", "many"));
        var all = await WfsDatabase.IdsAsync("true");
        Assert.Equal(25_000, all.Count);

        var byIndex = new List<List<long>>();
        foreach (var start in new[] { 0, 10_000, 20_000 })
        {
            byIndex.Add(Ids(await PageAsync(server, Q("many", $"&COUNT=10000&STARTINDEX={start}"))));
        }
        Assert.Equal([10_000, 10_000, 5_000], byIndex.Select(p => p.Count));
        Assert.Equal(all, byIndex.SelectMany(p => p).Order());

        var (followed, pages) = await FollowAsync(server, Q("many"));
        Assert.Equal(3, pages.Count);
        Assert.Equal(all, followed.Order());

        var last = await PageAsync(server, Q("many", "&COUNT=10000&STARTINDEX=20000"));
        var back = await PageAsync(server, Strip(last.Attribute("previous")!.Value));
        Assert.Equal(byIndex[1], Ids(back));
    }

    // ---- 25 ----

    [Theory]
    [InlineData("", "true")]
    [InlineData(
        "&BBOX=20000,10000,80000,60000",
        "ST_X(geom) BETWEEN 20000 AND 80000 AND ST_Y(geom) BETWEEN 10000 AND 60000"
    )]
    [InlineData("filter-kind-a", "kind = 'a'")]
    public async Task Hits_equal_the_number_of_keys(string more, string where)
    {
        more = more == "filter-kind-a" ? Fes(Equal("kind", "a")) : more;
        await using var server = await StartAsync(Layer("many", "many"));
        var expected = await WfsDatabase.IdsAsync(where);

        var (ids, _) = await FollowAsync(server, Q("many", more));

        Assert.Equal(expected, ids.Order());
        Assert.Equal(expected.Count, await HitsAsync(server, Q("many", more), json: false));
        Assert.Equal(expected.Count, await HitsAsync(server, Q("many", more), json: true));
    }

    // ---- 22 with rows ----

    private static readonly long[] _visible = [.. Enumerable.Range(1, 22).Select(i => (long)i)];

    [Theory]
    [InlineData("", "1-22")]
    [InlineData("&BBOX=-1e8,-1e8,1e8,1e8,EPSG:3857", "1-20")]
    [InlineData("&BBOX=0,0,10,10,EPSG:3857", "")]
    [InlineData("&BBOX=0,0,2000,1000,EPSG:3857", "1")]
    [InlineData("&BBOX=200,0,210,10,CRS:84", "")]
    [InlineData("always-true", "1-22")]
    [InlineData("not-outside", "1-22")]
    [InlineData("outside", "")]
    [InlineData("not-far", "1-20,22")]
    [InlineData("not-corner", "2-20,22")]
    public async Task Nothing_beyond_the_layer_filter_and_no_error_from_hidden_rows(string more, string expected)
    {
        const string Outside = "200,0,210,10";
        more = more switch
        {
            "always-true" => Fes(
                "<fes:Or><fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull>"
                    + "<fes:Not><fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull></fes:Not></fes:Or>"
            ),
            "not-outside" => Fes($"<fes:Not>{Envelope(Outside, "CRS:84")}</fes:Not>"),
            "outside" => Fes(Envelope(Outside, "CRS:84")),
            "not-far" => Fes($"<fes:Not>{Envelope("1e7,1e7,2e7,2e7", "EPSG:3857")}</fes:Not>"),
            "not-corner" => Fes($"<fes:Not>{Envelope("0,0,2000,1000", "EPSG:3857")}</fes:Not>"),
            _ => more,
        };
        await using var server = await StartAsync(Layer("guarded", "guarded", "    filter: { kind: [a, b] }\n"));
        // The hidden rows are there and are what the test says they are.
        Assert.Equal([101L, 102, 103, 104, 105, 106], await WfsDatabase.IdsAsync("id > 100", "guarded"));

        var ids = Ids(await PageAsync(server, Q("guarded", more + "&COUNT=1000"))).Order().ToList();

        Assert.Equal(Range(expected), ids);
        Assert.All(ids, id => Assert.Contains(id, _visible));
        Assert.Equal(ids.Count, await HitsAsync(server, Q("guarded", more), json: false));
    }

    private static List<long> Range(string text) =>
        [
            .. text.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(part =>
                {
                    var ends = part.Split('-').Select(long.Parse).ToArray();
                    return Enumerable.Range((int)ends[0], (int)(ends[^1] - ends[0] + 1)).Select(i => (long)i);
                }),
        ];
}
