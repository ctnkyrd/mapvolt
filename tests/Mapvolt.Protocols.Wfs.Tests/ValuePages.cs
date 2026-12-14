using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>The rows behind the stored pages about values, names and ids, as <see cref="GeometryPages"/>.</summary>
internal static class ValuePages
{
    /// <summary>One column of each type.</summary>
    public static readonly AttributeColumn[] Types =
    [
        new("boolean", AttributeType.Boolean),
        new("int32", AttributeType.Int32),
        new("int64", AttributeType.Int64),
        new("decimal", AttributeType.Decimal),
        new("double", AttributeType.Double),
        new("text", AttributeType.Text),
        new("date", AttributeType.Date),
        new("time", AttributeType.Time),
        new("local", AttributeType.LocalDateTime),
        new("instant", AttributeType.Instant),
        new("duration", AttributeType.Duration),
        new("bytes", AttributeType.Bytes),
        new("json", AttributeType.Json),
    ];

    public static readonly Dictionary<string, Page> All = new()
    {
        ["values"] = Page.Of(
            "samples",
            Samples.Wgs84,
            GeometryPages.Wgs84,
            ["id"],
            Types,
            [
                Row.Of(
                    [
                        "1",
                        "true",
                        "-2147483648",
                        "9223372036854775807",
                        "1234567890123456.00000001",
                        "1.6777216e+07",
                        "Ağrı & \"Van\" <1> ]]> \U0001F5FA",
                        "12026-01-01",
                        "23:59:59.999999",
                        "2026-12-14T09:30:00.5",
                        "2026-12-14T09:30:00Z",
                        "P1Y2M3DT4H5M6S",
                        "3q2+7w==",
                        "{\"a\": [1, 2.50],\n \"b\": \"x < y\"}",
                    ],
                    Shape.Point("32.5 39.25")
                ),
                Row.Of(["2", null, null, null, null, null, null, null, null, null, null, null, null, null]),
                Numbers("3", "NaN"),
                Numbers("4", "Infinity"),
                Numbers("5", "-Infinity"),
            ],
            multi: false
        ),
        ["names"] = Page.Of(
            "visits",
            Samples.Wgs84,
            GeometryPages.Wgs84,
            ["code", "at"],
            [
                new("2nd", AttributeType.Int32),
                new("a b", AttributeType.Text),
                new("a_xb", AttributeType.Text),
                new("a.b", AttributeType.Text),
                new("İlçe", AttributeType.Text),
                new("\U0001F600", AttributeType.Text),
                new("name", AttributeType.Text),
                new("description", AttributeType.Text),
                new("identifier", AttributeType.Text),
                new("geometry", AttributeType.Text),
            ],
            [
                Row.Of(
                    ["1.10", "2026-12-03 22:05:09", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10"],
                    Shape.Point("32.5 39.25")
                ),
                Row.Of(["-5", "", "2", null, null, null, null, null, null, null, null, null], Shape.Point("33 40")),
            ],
            multi: false,
            geometry: "the geom"
        ),
    };

    /// <summary>One row with one column, named value.</summary>
    public static Page OneValue(AttributeType type, byte[] text, string key = "1") =>
        Page.Of(
            "samples",
            Samples.Wgs84,
            GeometryPages.Wgs84,
            ["id"],
            [new("value", type)],
            [new Row([Encoding.UTF8.GetBytes(key), text], [])]
        );

    /// <summary>The words of PostgreSQL that are no numbers, in both columns that can have them.</summary>
    private static Row Numbers(string id, string word) =>
        Row.Of([id, null, null, null, word, word, null, null, null, null, null, null, null, null]);
}
