using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// The limits of the forms that the owner has not approved yet. Each number stands here only, so that a change is one
/// edit for every test.
/// </summary>
internal static class FormLimits
{
    /// <summary>Levels of arrays and objects that a JSON value may have and still be embedded.</summary>
    public const int JsonDepth = 60;

    /// <summary>Digits before the point that a numeric value may have and still be written as a number.</summary>
    public const int DecimalDigits = 4_300;
}

/// <summary>
/// One value of a typed column, written by both writers, and the checks that hold for every such page whatever the
/// value is: the page parses, has one feature, and that feature holds nothing but the value.
/// </summary>
internal static class ValueAnswers
{
    public static readonly XNamespace Ours = "urn:mapvolt:features";
    private static readonly XNamespace _gml = "http://www.opengis.net/gml/3.2";
    private static readonly string[] _collection =
    [
        "type",
        "numberMatched",
        "numberReturned",
        "timeStamp",
        "links",
        "features",
    ];
    private static readonly string[] _feature = ["type", "id", "geometry", "properties"];

    /// <summary>The ten types whose values are checked against a form.</summary>
    public static readonly AttributeType[] Checked =
    [
        AttributeType.Boolean,
        AttributeType.Int32,
        AttributeType.Int64,
        AttributeType.Decimal,
        AttributeType.Double,
        AttributeType.Date,
        AttributeType.Time,
        AttributeType.LocalDateTime,
        AttributeType.Instant,
        AttributeType.Json,
    ];

    /// <summary>The whole GeoJSON page, and the member value of its only feature. No member more on any level.</summary>
    public static (string Page, JsonElement Value) GeoJson(AttributeType type, byte[] text)
    {
        var page = ValuePages.OneValue(type, text).Write(layout => new GeoJsonWriter(layout));
        var root = JsonDocument.Parse(page).RootElement; // default options: at most 64 levels
        Assert.Equal(_collection, root.EnumerateObject().Select(member => member.Name));
        var feature = Assert.Single(root.GetProperty("features").EnumerateArray());
        Assert.Equal(_feature, feature.EnumerateObject().Select(member => member.Name));
        Assert.Equal("samples.1", feature.GetProperty("id").GetString());
        var member = Assert.Single(feature.GetProperty("properties").EnumerateObject());
        Assert.Equal("value", member.Name);
        return (page, member.Value);
    }

    /// <summary>The element value of the only feature of the GML page, or null if there is none.</summary>
    public static XElement? Gml(AttributeType type, byte[] text)
    {
        var page = ValuePages.OneValue(type, text).Write(layout => new GmlWriter(layout));
        var root = XDocument.Parse(page, LoadOptions.PreserveWhitespace).Root!;
        var feature = Assert.Single(root.Elements(SchemaRules.WfsNs + "member").Select(m => m.Elements().Single()));
        Assert.Equal(Ours + "samples", feature.Name);
        Assert.Equal("samples.1", (string?)feature.Attribute(_gml + "id"));
        var children = feature.Elements().ToList();
        Assert.All(children, child => Assert.Equal(Ours + "value", child.Name)); // OneValue rows have no geometry
        return children.SingleOrDefault();
    }

    /// <summary>GeoJSON writes the bytes of the input as they are.</summary>
    public static void AssertRaw(JsonElement value, string input) => Assert.Equal(input, value.GetRawText());

    /// <summary>GeoJSON writes the input as a string, with U+FFFD for broken UTF-8.</summary>
    public static void AssertString(JsonElement value, byte[] input)
    {
        Assert.Equal(JsonValueKind.String, value.ValueKind);
        Assert.Equal(RandomPage.Merge(Encoding.UTF8.GetString(input)), RandomPage.Merge(value.GetString()!));
    }

    /// <summary>GML writes the input as text, with U+FFFD for broken UTF-8 and for what XML 1.0 forbids.</summary>
    public static void AssertText(XElement? value, byte[] input)
    {
        Assert.NotNull(value);
        Assert.Equal(RandomPage.Merge(Allowed(Encoding.UTF8.GetString(input))), RandomPage.Merge(value.Value));
    }

    public static string Allowed(string text) =>
        string.Concat(
            text.EnumerateRunes()
                .Select(rune => rune.IsBmp && !XmlConvert.IsXmlChar((char)rune.Value) ? "�" : rune.ToString())
        );
}
