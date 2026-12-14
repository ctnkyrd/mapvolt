using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Values, names and ids in GML as a parser reads them.</summary>
public sealed class GmlValueTests
{
    private static readonly XNamespace _gml = "http://www.opengis.net/gml/3.2";
    private static readonly XNamespace _ours = "urn:mapvolt:features";
    private static readonly string[] _geometries =
    [
        "Point",
        "LineString",
        "Polygon",
        "MultiPoint",
        "MultiCurve",
        "MultiSurface",
        "MultiGeometry",
    ];

    private static GmlWriter Create(PageLayout layout) => new(layout);

    private static XElement Read(Page page, int rowsPerBatch = 1_024) =>
        XDocument.Parse(page.Write(Create, rowsPerBatch), LoadOptions.PreserveWhitespace).Root!;

    /// <summary>What a parser gives back: the same text, and U+FFFD for what XML 1.0 forbids.</summary>
    [Theory]
    [InlineData("<a href=\"x\">&amp;</a>", "<a href=\"x\">&amp;</a>")]
    [InlineData("]]>", "]]>")]
    [InlineData("a\r\nb\rc\nd\te", "a\r\nb\rc\nd\te")] // a bare CR would become a line feed
    [InlineData("  ", "  ")]
    [InlineData("Infinity", "Infinity")] // a text, not a number
    [InlineData("\u0085\u2028\U0001F600\uFFFD", "\u0085\u2028\U0001F600\uFFFD")]
    [InlineData("a\u0001\u0008\u000B\u001Fb", "a\uFFFD\uFFFD\uFFFD\uFFFDb")]
    [InlineData("a\uFFFE\uFFFFb\u007F", "a\uFFFD\uFFFDb\u007F")]
    [InlineData("", "")] // an element without text, not a missing one
    public void A_text_comes_back(string text, string expected)
    {
        var row = Read(ValuePages.OneValue(AttributeType.Text, Encoding.UTF8.GetBytes(text)))
            .Descendants(_ours + "samples");

        Assert.Equal(expected, Assert.Single(row.Elements(_ours + "value")).Value);
    }

    [Theory]
    [InlineData(new byte[] { 0x61, 0xFF, 0x62 }, "a\uFFFDb")]
    [InlineData(new byte[] { 0x61, 0xC4, 0x3C }, "a\uFFFD<")] // the start of a letter, then a character to escape
    [InlineData(new byte[] { 0x61, 0xF0, 0x9F, 0x98 }, "a\uFFFD")] // the text ends inside a character
    public void Broken_UTF8_becomes_a_replacement_character(byte[] text, string expected)
    {
        var value = Read(ValuePages.OneValue(AttributeType.Text, text)).Descendants(_ours + "value").Single().Value;

        Assert.Equal(expected, RandomPage.Merge(value));
    }

    [Fact]
    public void Digits_are_kept_however_many()
    {
        const string digits = "1234567890123456789012345678901234567890.0123456789";

        var page = ValuePages.OneValue(AttributeType.Decimal, Encoding.UTF8.GetBytes(digits));

        Assert.Equal(digits, Read(page).Descendants(_ours + "value").Single().Value);
    }

    /// <summary>3 MB. The lengths of the characters make every kind of cut between two pieces of 4,096 bytes.</summary>
    [Fact]
    public void A_long_text_is_not_cut_inside_a_character()
    {
        var text = string.Concat(Enumerable.Repeat("a<ğ€\r\U0001F5FA", 250_000));

        var value = Read(ValuePages.OneValue(AttributeType.Text, Encoding.UTF8.GetBytes(text)))
            .Descendants(_ours + "value")
            .Single()
            .Value;

        Assert.True(text == value, "The text has changed."); // Assert.Equal would print 3 MB
    }

    /// <summary>The target gives at most 4,096 bytes at once.</summary>
    [Fact]
    public void A_long_key_arrives_whole()
    {
        var key = new string('.', 3_000); // seven characters each in the id

        var page = ValuePages.OneValue(AttributeType.Text, [], key);

        var feature = Read(page).Descendants(_ours + "samples").Single();
        Assert.Equal($"samples.{key.Replace(".", "_x002E_")}", (string?)feature.Attribute(_gml + "id"));
    }

    /// <summary>The schema of GML 3.2.2 made the attribute optional, 3.2.1 asks for it, and clients expect it.</summary>
    [Fact]
    public void Every_geometry_has_an_id_and_only_the_outer_one_a_system()
    {
        foreach (var name in new[] { "single-geometries", "multi-geometries" })
        {
            foreach (var feature in Read(GeometryPages.All[name]).Descendants(_ours + "shapes"))
            {
                AssertIds(feature, (string)feature.Attribute(_gml + "id")!);
            }
        }
    }

    [Fact]
    public void Random_pages_are_well_formed_and_hold_every_value()
    {
        var random = new Random(20261214);
        var shapes = 0;
        for (var i = 0; i < 400; i++)
        {
            var page = RandomPage.Make(random);
            var root = Read(page, rowsPerBatch: random.Next(1, 4));
            var layer = page.Layout.Layer.Definition.Name;

            var features = root.Elements(SchemaRules.WfsNs + "member").Select(member => member.Elements().Single());
            Assert.Equal(page.Rows.Length, features.Count());
            var ids = root.Descendants()
                .Attributes(_gml + "id")
                .Select(id => XmlConvert.VerifyNCName(id.Value))
                .ToList();
            Assert.Equal(ids.Count, ids.Distinct().Count());
            foreach (var (feature, row) in features.Zip(page.Rows))
            {
                Assert.Equal(_ours + layer, feature.Name);
                var id = (string)feature.Attribute(_gml + "id")!;
                var keyLength = page.Layout.Layer.Facts.Key.Length;
                Assert.Equal(
                    row.Texts[..keyLength].Select(text => Encoding.UTF8.GetString(text!)),
                    id[(layer.Length + 1)..].Split('.').Select(XmlConvert.DecodeName)
                );
                AssertValues(feature, page.Layout.Columns, row.Texts[keyLength..], row.Shapes.Length > 0);
                AssertIds(feature, id);
                var numbers = feature.Descendants().Where(e => e.Name.LocalName is "pos" or "posList");
                Assert.Equal(
                    RandomPage.Numbers(row, page.Layout.Crs.NorthFirst),
                    numbers
                        .SelectMany(element => element.Value.Split(' '))
                        .Select(number => double.Parse(number, CultureInfo.InvariantCulture))
                );
                shapes += row.Shapes.Length;
            }
        }
        Assert.InRange(shapes, 500, int.MaxValue); // or the test says nothing
    }

    /// <summary>Exactly the columns that have a value, in their order, and then the geometry.</summary>
    private static void AssertValues(
        XElement feature,
        IReadOnlyList<AttributeColumn> columns,
        byte[]?[] texts,
        bool hasShape
    )
    {
        var expected = columns
            .Zip(texts)
            .Where(pair => pair.Second is not null)
            .Select(pair => (pair.First.Name, RandomPage.Merge(Allowed(Encoding.UTF8.GetString(pair.Second!)))))
            .ToList();
        var elements = feature.Elements().ToList();
        if (hasShape)
        {
            Assert.Equal(_ours + "the_x0020_geom", elements[^1].Name);
            elements.RemoveAt(elements.Count - 1);
        }
        Assert.All(elements, element => Assert.Equal(_ours, element.Name.Namespace));
        Assert.Equal(
            expected,
            elements.Select(element => (XmlConvert.DecodeName(element.Name.LocalName), RandomPage.Merge(element.Value)))
        );
    }

    private static string Allowed(string text) =>
        string.Concat(
            text.EnumerateRunes()
                .Select(rune => rune.IsBmp && !XmlConvert.IsXmlChar((char)rune.Value) ? "\uFFFD" : rune.ToString())
        );

    /// <summary>The outer geometry is id.g, its parts are id.g.1 and on in the order of the page.</summary>
    private static void AssertIds(XElement feature, string id)
    {
        var geometries = feature
            .Descendants()
            .Where(element => element.Name.Namespace == _gml && _geometries.Contains(element.Name.LocalName))
            .ToList();
        Assert.Equal(
            geometries.Select((_, i) => i == 0 ? $"{id}.g" : $"{id}.g.{i}"),
            geometries.Select(element => (string?)element.Attribute(_gml + "id"))
        );
        Assert.Equal(
            geometries.Take(1),
            feature.Descendants().Where(element => element.Attribute("srsName") is not null)
        );
    }

    /// <summary>The second batch of a page: 1,024 rows, and not one object for each of them.</summary>
    [Fact]
    public void Rows_cost_no_objects() => AssertNoObjects(Create);

    internal static void AssertNoObjects(Func<PageLayout, IFeatureWriter> create)
    {
        var page = ValuePages.All["values"];
        Row[] rows =
        [
            .. Enumerable
                .Range(0, 1_024)
                .Select(i => page.Rows[0] with { Shapes = [Shape.Polygon($"{i}.5 1, 2 1, 2 2")] }),
        ];
        using var chunk = FakeChunk.Of(rows);
        using var batch = new FakeBatch(rows);
        var writer = create(page.Layout);
        var body = new ExactTarget(capacity: 4 << 20);
        writer.WriteBatch(chunk, rows.Length, batch, batch.Answer, body);
        Assert.InRange(body.Written.Length, 1, 2 << 20); // the second batch fits too

        var before = GC.GetAllocatedBytesForCurrentThread();
        writer.WriteBatch(chunk, rows.Length, batch, batch.Answer, body);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(bytes, 0, rows.Length * 8); // the smallest object takes 24 bytes
    }
}
