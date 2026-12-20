using System.Text;
using System.Text.Json;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;
using static Mapvolt.Protocols.Wfs.Tests.ValueAnswers;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Embedded JSON has no number with more digits before the point than a numeric may have (section 10 of the
/// specification). Python's json refuses a whole page that holds a longer integer, and PostgreSQL keeps such a number
/// in json and jsonb, so whoever writes rows could otherwise break every page for those clients without any retype.
/// </summary>
public sealed class JsonNumberDigitTests
{
    private const string Json = "&OUTPUTFORMAT=application/geo%2Bjson";
    private const string GetSamples = "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:samples&COUNT=5";

    private static readonly string _most = new('9', FormLimits.DecimalDigits);
    private static readonly string _tooMany = _most + "9";

    /// <summary>The limit is on digits before the point, so a fraction or an exponent of any length stays.</summary>
    public static TheoryData<string> Embedded =>
        [
            "{\"a\":" + _most + "}",
            "[-" + _most + "]",
            "[1e5]",
            "[0." + new string('7', 5_000) + "]",
            "[" + _most + "e5]",
            "[" + _most + ".5]",
        ];

    public static TheoryData<string> TooLong =>
        [
            "{\"a\":" + _tooMany + "}",
            "[-" + _tooMany + "]",
            "[" + _tooMany + ".5]",
            _tooMany,
            "[1,{\"b\":[" + _tooMany + "]}]",
        ];

    [Theory]
    [MemberData(nameof(Embedded))]
    public void A_number_within_the_digits_of_a_numeric_is_embedded_as_it_is(string value)
    {
        var input = Encoding.UTF8.GetBytes(value);

        AssertRaw(GeoJson(AttributeType.Json, input).Value, value);
        AssertText(Gml(AttributeType.Json, input), input);
    }

    [Theory]
    [MemberData(nameof(TooLong))]
    public void A_number_with_more_digits_before_the_point_makes_the_value_a_string(string value)
    {
        var input = Encoding.UTF8.GetBytes(value);

        AssertString(GeoJson(AttributeType.Json, input).Value, input);
        AssertText(Gml(AttributeType.Json, input), input);
    }

    /// <summary>Over HTTP: the value is a string and the operator learns of it, without seeing it.</summary>
    [Theory]
    [MemberData(nameof(TooLong))]
    public async Task A_number_that_is_too_long_is_counted_in_the_Warning(string value)
    {
        await using var server = Start(rows: 0);
        server.Source.Rows =
        [
            new Dictionary<string, string?> { ["id"] = "1", ["json"] = value },
            new Dictionary<string, string?> { ["id"] = "2", ["json"] = "[1]" },
        ];

        var features = JsonDocument
            .Parse(await AnswerAsync(server, GetSamples + Json, OutputFormats.GeoJson))
            .RootElement.GetProperty("features");

        var json = features.EnumerateArray().Select(f => f.GetProperty("properties").GetProperty("json")).ToList();
        Assert.Equal(JsonValueKind.String, json[0].ValueKind);
        Assert.Equal(value, json[0].GetString());
        Assert.Equal("[1]", json[1].GetRawText());
        var warning = Assert.Single(server.Log.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Field("Column") is not null
        );
        Assert.Equal(("samples", "json"), (warning.Field("Layer"), warning.Field("Column")));
        Assert.Equal((1L, 1L), (WarningCounts.Number(warning, "Values"), WarningCounts.Number(warning, "Pages")));
        ValueWarningTests.AssertNoValue(server.Log, _tooMany);
    }
}

/// <summary>The numbers that the named values of a Warning begin with.</summary>
internal static class WarningCounts
{
    /// <summary>A count may come as 10 or as "10 pages"; -1 if there is none.</summary>
    public static long Number(LogEntry entry, string name)
    {
        var digits = new string([.. (entry.Field(name) ?? "").TakeWhile(c => char.IsAsciiDigit(c) || c == ',')]);
        return long.TryParse(digits.Replace(",", "", StringComparison.Ordinal), out var number) ? number : -1;
    }

    /// <summary>Warnings of the product that name a column: layer, column, values, pages.</summary>
    public static List<(string? Layer, string? Column, long Values, long Pages)> Of(LogLines log) =>
        [
            .. log
                .Entries.Where(entry =>
                    entry.Category.StartsWith("Mapvolt", StringComparison.Ordinal)
                    && entry.Level == LogLevel.Warning
                    && entry.Field("Column") is not null
                )
                .Select(entry =>
                    (entry.Field("Layer"), entry.Field("Column"), Number(entry, "Values"), Number(entry, "Pages"))
                ),
        ];
}
