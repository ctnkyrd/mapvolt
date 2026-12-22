using System.Globalization;
using System.Text.RegularExpressions;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>Criterion 14: the headers that say how a map was made.</summary>
[Trait("Criterion", "14")]
public sealed partial class Criterion14_HeaderTests(TestDatabase database, Criterion14_HeaderTests.City city)
    : IClassFixture<Criterion14_HeaderTests.City>
{
    public sealed class City()
        : SharedServer(
            Documents.WithLayers(
                """
                  compass: { source: city, table: mapvolt_acceptance.compass }
                  points: { source: city, table: mapvolt_acceptance.many_points, styles: { default: { rules: [
                    { symbol: { shape: circle, size: 8, fill: "#d02010" } } ] } } }
                  second_line: { source: city, table: mapvolt_acceptance.crossing, styles: { default: { rules: [
                    { when: { id: 2 }, stroke: { color: "#d02010", width: 2 } } ] } } }
                  close_up: { source: city, table: mapvolt_acceptance.many_points, styles: { default: { rules: [
                    { scale: { to: 100 }, symbol: { shape: circle, size: 8, fill: "#d02010" } } ] } } }
                  nothing_here: { source: city, table: mapvolt_acceptance.nothing_here }
                """
            )
        );

    /// <summary>Until overviews exist there is one way to draw. A document of --config is no stored revision, so it is 0.</summary>
    [Fact]
    public async Task A_map_names_its_path_and_its_revision()
    {
        using var answer = await DrawAsync();

        Assert.Equal("live", Assert.Single(answer.Headers.GetValues("Mapvolt-Path")));
        Assert.Equal("0", Assert.Single(answer.Headers.GetValues("Mapvolt-Revision")));
    }

    /// <summary>
    /// The form is that of W3C Server Timing: name;dur=milliseconds, separated by commas. The stages are those of the
    /// time budget in section 4 of the design: fetch, decode, draw, PNG. The last entry is no stage but the rows.
    /// </summary>
    [Fact]
    public async Task Server_Timing_names_the_stages_with_their_milliseconds()
    {
        using var answer = await DrawAsync();

        var entries = Entries(answer);
        Assert.Matches(Rows(), entries[^1]);
        var names = new List<string>();
        foreach (var stage in entries[..^1])
        {
            var parts = Stage().Match(stage);
            Assert.True(parts.Success, $"'{stage}' is not name;dur=number.");
            Assert.InRange(double.Parse(parts.Groups["ms"].Value, CultureInfo.InvariantCulture), 0, 60_000);
            names.Add(parts.Groups["name"].Value.ToLowerInvariant());
        }
        Assert.Contains("fetch", names);
        Assert.Contains("decode", names);
        Assert.Contains("draw", names);
        Assert.Contains(names, name => name is "png" or "encode");
    }

    /// <summary>
    /// Section 13, "What an answer says about the work". The box is 1,000 x 700 units at one unit per pixel. The points
    /// lie 100 units apart and begin 50 inside of the corner: 10 to the east times 7 to the north. The nearest point
    /// outside is 50 pixels away, far more than the margin of a query. The compass has two rows there, and the two
    /// lines that no rule draws are not read. PostGIS counts the same boxes.
    /// </summary>
    [Theory]
    [InlineData("points", 70)]
    [InlineData("compass", 2)]
    [InlineData("points,compass", 72)]
    [InlineData("second_line", 1)]
    [InlineData("nothing_here", 0)]
    [InlineData("close_up", 0)]
    public async Task Server_Timing_ends_with_the_rows_that_were_read(string layers, int rows)
    {
        const string InBox = "geom && ST_MakeEnvelope(3600000, 4800000, 3601000, 4800700, 3857)";
        Assert.Equal(70L, await CountAsync("many_points where " + InBox));
        Assert.Equal(2L, await CountAsync("compass where " + InBox));
        Assert.Equal(1L, await CountAsync("crossing where id = 2 and " + InBox));

        using var answer = await DrawAsync(
            MapQuery.Of(layers.Split(',')).Box(3600000, 4800000, 3601000, 4800700).Size(1000, 700)
        );

        Assert.Equal($"rows;desc=\"{rows}\"", Entries(answer)[^1]);
    }

    private Task<long> CountAsync(string what) =>
        database.ReadAsync<long>("select count(*) from mapvolt_acceptance." + what);

    private static string[] Entries(HttpResponseMessage answer) =>
        string.Join(',', answer.Headers.GetValues("Server-Timing")).Split(',', StringSplitOptions.TrimEntries);

    private async Task<HttpResponseMessage> DrawAsync(MapQuery? query = null)
    {
        var server = await city.GetAsync(database);
        var answer = await server.Client.GetAsync(
            (query ?? MapQuery.Of("compass")).ToString(),
            TestContext.Current.CancellationToken
        );
        _ = await Wms.ReadMapAsync(answer);
        return answer;
    }

    [GeneratedRegex(@"^(?<name>[A-Za-z0-9_-]+);dur=(?<ms>\d+(\.\d+)?)$")]
    private static partial Regex Stage();

    [GeneratedRegex("^rows;desc=\"[0-9]+\"$")]
    private static partial Regex Rows();
}
