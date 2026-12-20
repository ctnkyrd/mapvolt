using System.Text;
using System.Text.Json;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.ValueAnswers;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// A typed value is written as its type only if its text has the form that PostgreSQL gives for that type (section 10 of
/// the specification). Anything else is null in GeoJSON and no element in GML; JSON that is not one valid value becomes
/// a JSON string. The texts come from the specification and from what PostgreSQL sends, never from the writers.
/// </summary>
public sealed class ValueFormTests
{
    private const int Depth = FormLimits.JsonDepth;
    private const int Digits = FormLimits.DecimalDigits;

    private static readonly string _nines = new('9', Digits);

    public static TheoryData<AttributeType, string> Fitting =>
        new()
        {
            { AttributeType.Boolean, "true" },
            { AttributeType.Boolean, "false" },
            { AttributeType.Int32, "0" },
            { AttributeType.Int32, "-0" },
            { AttributeType.Int32, "7" },
            { AttributeType.Int32, "-2147483648" },
            { AttributeType.Int32, "2147483647" },
            { AttributeType.Int64, "-9223372036854775808" },
            { AttributeType.Int64, "9223372036854775807" },
            { AttributeType.Int64, "2147483648" },
            { AttributeType.Int64, "-0" },
            { AttributeType.Decimal, "0" },
            { AttributeType.Decimal, "-0" },
            { AttributeType.Decimal, "0.0" },
            { AttributeType.Decimal, "1.50" },
            { AttributeType.Decimal, "-12.000001" },
            { AttributeType.Decimal, "1234567890123456789012345678901234567890.0123456789" },
            { AttributeType.Decimal, _nines },
            { AttributeType.Decimal, _nines + ".5" },
            { AttributeType.Double, "0" },
            { AttributeType.Double, "-0" },
            { AttributeType.Double, "1.5" },
            { AttributeType.Double, "1e+100" },
            { AttributeType.Double, "1.5e-07" },
            { AttributeType.Double, "1.6777216e+07" },
            { AttributeType.Double, "1E-05" },
            { AttributeType.Double, "-1e-300" },
            { AttributeType.Double, "1e-999" }, // rounds to 0, which is finite
            { AttributeType.Double, "1.7976931348623157e308" },
            { AttributeType.Date, "2026-12-14" },
            { AttributeType.Date, "0001-01-01" },
            { AttributeType.Date, "12026-01-01" },
            { AttributeType.Time, "23:59:59.999999" },
            { AttributeType.Time, "00:00:00" },
            { AttributeType.Time, "24:00:00" },
            { AttributeType.LocalDateTime, "2026-12-14T09:30:00.5" },
            { AttributeType.LocalDateTime, "2026-12-14T09:30:00" },
            { AttributeType.Instant, "2026-12-14T09:30:00Z" },
            { AttributeType.Instant, "2026-12-14T09:30:00.123456Z" },
        };

    public static IEnumerable<TheoryDataRow<AttributeType, string>> NotFitting =>
        [
            .. Of(
                AttributeType.Boolean,
                ["t", "f", "TRUE", "True", "1", "0", " true", "true ", "yes", "", "null", "\"true\""],
                ["true,\"x\":1", "true}]}"]
            ),
            .. Of(
                AttributeType.Int32,
                ["2147483648", "-2147483649", "99999999999", "+1", " 1", "1 ", "1\n", "01", "00", "1.5", "1e5"],
                ["1E5", "-", "", "Infinity", "-Infinity", "NaN", "0x10", "\u0661\u0662", "\uFF11", "1}"],
                ["1,\"admin\":true"]
            ),
            .. Of(
                AttributeType.Int64,
                ["9223372036854775808", "-9223372036854775809", "18446744073709551616"],
                ["+1", "1.0", "1e5", "Infinity", "NaN", "1\n"]
            ),
            .. Of(
                AttributeType.Decimal,
                [_nines + "9", "1e5", "1E+5", ".5", "5.", "+1", " 1", "01", "1.2.3", "", "abc", "Inf", "infinity"],
                ["1,\"x\":2", "NaN,\"x\":1"]
            ),
            .. Of(
                AttributeType.Double,
                ["1e999", "1.8e308", "-1e309", "1" + new string('0', 400), "+1", ".5", "5.", "1e", "1e+", "01"],
                [" 1", "1 ", "", "inf", "nan", "Infinity ", "0x1p3", "1_000"],
                ["1,\"x\":2", "NaN,\"x\":1", "-Infinity,\"x\":1"]
            ),
            .. Of(
                AttributeType.Date,
                ["2024-01-01 00:00:00+03", "2024-1-01", "26-12-14", "2026-12-14T00:00:00", " 2026-12-14", ""],
                ["infinity", "2026-12-14\",\"x\":\""]
            ),
            .. Of(AttributeType.Time, ["12:00:00+03", "12:00", "12:00:00.1234567", "1:00:00"]),
            .. Of(AttributeType.LocalDateTime, ["2024-01-01", "2026-12-14 09:30:00", "2026-12-14T09:30:00Z"]),
            .. Of(AttributeType.Instant, ["2024-01-01T16:00:00+03Z", "2026-12-14T09:30:00+00Z", "2026-12-14T09:30:00"]),
        ];

    /// <summary>JSON that is one value of at most the allowed depth. It is embedded byte for byte.</summary>
    public static TheoryData<string> EmbeddedJson =>
        [
            "{ \"b\":1,\r\n\t\"b\" : [1.50, \"\\u00e9\\/<İ>\", null] }",
            "null",
            "\"text\"",
            "\"\\ud800\"", // a lone surrogate stays inside the value
            "\"\\u0000\"",
            "1e999",
            new string('[', Depth) + new string(']', Depth),
            string.Concat(Enumerable.Repeat("{\"a\":[", Depth / 2)) + string.Concat(Enumerable.Repeat("]}", Depth / 2)),
        ];

    /// <summary>Text that is not exactly one JSON value, or one that is too deep. It becomes a JSON string.</summary>
    public static TheoryData<string> JsonAsText =>
        [
            "",
            "  ",
            "{\"a\":1},\"x\":{\"b\":2}",
            "1 2",
            "[1,]",
            "[1}",
            "{'a':1}",
            "NaN",
            "Infinity",
            "/*c*/1",
            "\uFEFF1",
            new string('[', Depth + 1) + new string(']', Depth + 1),
            new string('[', 5_000) + new string(']', 5_000),
            "\"a\u0001b\"",
        ];

    public static TheoryData<string> AllJson => [.. EmbeddedJson, .. JsonAsText, "  [1]  "];

    [Theory]
    [MemberData(nameof(Fitting))]
    public void A_value_in_the_form_of_its_type_is_written_as_that_type(AttributeType type, string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);

        var (_, value) = GeoJson(type, bytes);
        var element = Gml(type, bytes);

        if (type is AttributeType.Date or AttributeType.Time or AttributeType.LocalDateTime or AttributeType.Instant)
        {
            Assert.Equal(JsonValueKind.String, value.ValueKind);
            Assert.Equal(input, value.GetString());
        }
        else
        {
            AssertRaw(value, input);
        }
        Assert.Equal(input, element?.Value);
    }

    [Theory]
    [MemberData(nameof(NotFitting))]
    public void A_value_without_the_form_of_its_type_is_null_and_has_no_element(AttributeType type, string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);

        Assert.Equal(JsonValueKind.Null, GeoJson(type, bytes).Value.ValueKind);
        Assert.Null(Gml(type, bytes));
    }

    /// <summary>xsd:decimal has no word for them, and JSON has none either.</summary>
    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void The_words_of_numeric_are_null_and_have_no_element(string word)
    {
        var bytes = Encoding.UTF8.GetBytes(word);

        Assert.Equal(JsonValueKind.Null, GeoJson(AttributeType.Decimal, bytes).Value.ValueKind);
        Assert.Null(Gml(AttributeType.Decimal, bytes));
    }

    /// <summary>xsd:double has its own words for them.</summary>
    [Theory]
    [InlineData("NaN", "NaN")]
    [InlineData("Infinity", "INF")]
    [InlineData("-Infinity", "-INF")]
    public void The_words_of_double_are_null_in_GeoJSON_and_words_of_xsd_in_GML(string word, string xsd)
    {
        var bytes = Encoding.UTF8.GetBytes(word);

        Assert.Equal(JsonValueKind.Null, GeoJson(AttributeType.Double, bytes).Value.ValueKind);
        Assert.Equal(xsd, Gml(AttributeType.Double, bytes)?.Value);
    }

    [Theory]
    [MemberData(nameof(EmbeddedJson))]
    public void One_JSON_value_within_the_depth_is_embedded_as_it_is(string input) =>
        AssertRaw(GeoJson(AttributeType.Json, Encoding.UTF8.GetBytes(input)).Value, input);

    /// <summary>The bytes around the value stay too: the check reads to the end and does not change what it read.</summary>
    [Fact]
    public void Spaces_around_one_JSON_value_are_kept()
    {
        var (page, value) = GeoJson(AttributeType.Json, "  [1]  "u8.ToArray());

        Assert.Equal("[1]", value.GetRawText());
        Assert.Contains("\"value\":  [1]  }", page, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(JsonAsText))]
    public void Text_that_is_not_one_JSON_value_within_the_depth_becomes_a_string(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);

        AssertString(GeoJson(AttributeType.Json, bytes).Value, bytes);
    }

    /// <summary>A database that is not UTF-8 can send such bytes for a json column.</summary>
    [Fact]
    public void JSON_with_broken_UTF8_becomes_a_string_with_a_replacement_character()
    {
        byte[] bytes = [(byte)'"', (byte)'a', 0xFF, (byte)'b', (byte)'"'];

        AssertString(GeoJson(AttributeType.Json, bytes).Value, bytes);
        AssertText(Gml(AttributeType.Json, bytes), bytes);
    }

    /// <summary>GML has JSON as xsd:string, so every text stays, escaped as any text.</summary>
    [Theory]
    [MemberData(nameof(AllJson))]
    public void JSON_in_GML_is_always_its_text(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);

        AssertText(Gml(AttributeType.Json, bytes), bytes);
    }

    private static IEnumerable<TheoryDataRow<AttributeType, string>> Of(AttributeType type, params string[][] inputs) =>
        inputs.SelectMany(list => list).Select(input => new TheoryDataRow<AttributeType, string>(type, input));
}
