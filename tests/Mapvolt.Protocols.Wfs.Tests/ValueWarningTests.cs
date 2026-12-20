using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// The operator learns of values that do not have the form of their column's type: one Warning per layer and column at
/// the 1st, 10th, 100th page and so on, counted per configuration. The text of the Warning is not fixed yet, so only its
/// named values are read. No log line holds a value.
/// </summary>
public sealed class ValueWarningTests
{
    private const string Hostile = "x\"";
    private const string Json = "&OUTPUTFORMAT=application/geo%2Bjson";
    private static readonly XNamespace _ours = "urn:mapvolt:features";

    /// <summary>The integer column floors holds 7, then a text that only a retype to text can bring.</summary>
    private static TestServer StartWithFloors(params string[] floors)
    {
        var server = Start(rows: 0);
        server.Source.Rows =
        [
            .. floors.Select((value, i) => new Dictionary<string, string?> { ["id"] = $"{i + 1}", ["floors"] = value }),
        ];
        return server;
    }

    [Fact]
    public async Task A_column_is_reported_at_the_1st_and_the_10th_page_and_again_after_a_new_configuration()
    {
        await using var server = StartWithFloors("7", Hostile);

        var features = JsonDocument
            .Parse(await AnswerAsync(server, Get + Json + "&COUNT=5", OutputFormats.GeoJson))
            .RootElement.GetProperty("features");
        Assert.Equal("7", features[0].GetProperty("properties").GetProperty("floors").GetRawText());
        Assert.Equal(JsonValueKind.Null, features[1].GetProperty("properties").GetProperty("floors").ValueKind);
        Assert.Equal([("parcels", "floors", 1L, 1L)], Warnings(server.Log));
        Assert.Single(server.Log.Entries, entry => IsMapvolt(entry) && entry.Level >= LogLevel.Warning);

        var members = (await PageAsync(server, Get)).Descendants(_ours + "parcels").ToList();
        Assert.Equal(["7"], members[0].Elements(_ours + "floors").Select(element => element.Value));
        Assert.Empty(members[1].Elements(_ours + "floors"));
        for (var request = 3; request <= 9; request++)
        {
            await AnswerAsync(
                server,
                request % 2 == 0 ? Get : Get + Json,
                request % 2 == 0 ? OutputFormats.Gml : OutputFormats.GeoJson
            );
        }
        Assert.Single(Warnings(server.Log)); // requests 2 to 9 log nothing

        await AnswerAsync(server, Get + Json, OutputFormats.GeoJson);
        Assert.Equal([("parcels", "floors", 1L, 1L), ("parcels", "floors", 10L, 10L)], Warnings(server.Log));

        server.Snapshots.Current = Filters.Document with { }; // the same layers, loaded again
        await PageAsync(server, Get);
        Assert.Equal(("parcels", "floors", 1L, 1L), Warnings(server.Log)[^1]);
        Assert.Equal(3, Warnings(server.Log).Count);

        AssertNoValue(server.Log, Hostile);
    }

    /// <summary>The words of PostgreSQL for numbers that are none have the form of double and numeric.</summary>
    [Fact]
    public async Task Pages_whose_values_all_fit_log_nothing()
    {
        await using var server = StartWithFloors("7", "-2147483648", "2147483647");
        string[] words = ["NaN", "Infinity", "-Infinity"];
        for (var i = 0; i < server.Source.Rows.Count; i++)
        {
            (server.Source.Rows[i]["area"], server.Source.Rows[i]["price"]) = (words[i], words[2 - i]);
        }

        await AnswerAsync(server, Get + Json, OutputFormats.GeoJson);
        await PageAsync(server, Get);

        Assert.DoesNotContain(server.Log.Entries, entry => IsMapvolt(entry) && entry.Level >= LogLevel.Warning);
    }

    /// <summary>PROPERTYNAME picks columns, so the place of a column on the page is not its place in the table.</summary>
    [Fact]
    public async Task The_Warning_names_the_column_of_the_value_whatever_columns_the_request_picks()
    {
        await using var server = StartWithFloors(Hostile);

        await PageAsync(server, Get + "&PROPERTYNAME=floors,ad");

        Assert.Equal([("parcels", "floors", 1L, 1L)], Warnings(server.Log));
    }

    /// <summary>Pages that end at the same time are each counted once, so the 10th page is reported once.</summary>
    [Fact]
    public async Task Pages_at_the_same_time_are_counted_once_each()
    {
        await using var server = StartWithFloors(Hostile);
        await PageAsync(server, Get);

        await Task.WhenAll(Enumerable.Range(0, 9).Select(_ => PageAsync(server, Get)));

        Assert.Equal([("parcels", "floors", 1L, 1L), ("parcels", "floors", 10L, 10L)], Warnings(server.Log));
    }

    /// <summary>GeoJSON without COUNT on more features than one page: the page was written, so it is counted.</summary>
    [Fact]
    public async Task A_page_that_is_refused_after_it_was_written_is_still_reported()
    {
        await using var server = StartWithFloors(Hostile, "7", "7", "7");
        server.Snapshots.Current = Filters.Document with { Server = Samples.Server(pageFeatures: 3) };

        Assert.Equal(
            new OwsError(
                "InvalidParameterValue",
                "count",
                "Layer parcels has more than 3 features here, and a GeoJSON map would not show that some are missing. "
                    + "Ask for a smaller BBOX, or send COUNT and read on with STARTINDEX."
            ),
            await server.GetErrorAsync(Get + Json)
        );
        Assert.Equal([("parcels", "floors", 1L, 1L)], Warnings(server.Log));
        AssertNoValue(server.Log, Hostile);
    }

    /// <summary>Warnings that name a column, with the numbers that their values begin with.</summary>
    private static List<(string? Layer, string? Column, long Values, long Pages)> Warnings(LogLines log) =>
        [
            .. log
                .Entries.Where(entry =>
                    IsMapvolt(entry) && entry.Level == LogLevel.Warning && entry.Field("Column") is not null
                )
                .Select(entry =>
                    (entry.Field("Layer"), entry.Field("Column"), Number(entry, "Values"), Number(entry, "Pages"))
                ),
        ];

    private static bool IsMapvolt(LogEntry entry) => entry.Category.StartsWith("Mapvolt", StringComparison.Ordinal);

    /// <summary>A count may come as 10 or as "10 pages"; -1 if there is none.</summary>
    private static long Number(LogEntry entry, string name)
    {
        var digits = new string([.. (entry.Field(name) ?? "").TakeWhile(c => char.IsAsciiDigit(c) || c == ',')]);
        return long.TryParse(digits.Replace(",", "", StringComparison.Ordinal), out var number) ? number : -1;
    }

    internal static void AssertNoValue(LogLines log, string value) =>
        Assert.DoesNotContain(log.Entries, entry =>
            entry.Text.Contains(value, StringComparison.Ordinal)
            || entry.Fields.Any(field => $"{field.Value}".Contains(value, StringComparison.Ordinal))
        );
}
