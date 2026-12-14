using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Pages of GeoJSON against the stored files, and their values as a parser reads them.</summary>
public sealed class GeoJsonPageTests
{
    private static readonly JsonSerializerOptions _plain = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>GeoJSON has no name of the system, so only one page for each order of the axes.</summary>
    private static readonly string[] _onlyGml =
    [
        "crs-4326-http",
        "crs-4326-short",
        "crs-4326-old",
        "crs-84-http",
        "crs-84-short",
        "crs-84-ogc",
    ];

    private static Dictionary<string, Page> Pages => GeometryPages.All.Concat(ValuePages.All).ToDictionary();

    public static TheoryData<string> Names => [.. Pages.Keys.Except(_onlyGml)];

    private static GeoJsonWriter Create(PageLayout layout) => new(layout);

    private static JsonElement Read(Page page, int rowsPerBatch = 1_024) =>
        JsonDocument.Parse(page.Write(Create, rowsPerBatch)).RootElement;

    [Theory]
    [MemberData(nameof(Names))]
    public void A_page_is_the_stored_file(string name) => Pages[name].AssertIs($"{name}.geojson", Create, Plain);

    /// <summary>The client tests read every file, so none may lie there without a page behind it.</summary>
    [Fact]
    public void Every_stored_file_belongs_to_a_page()
    {
        var expected = Pages
            .Keys.Append("hits")
            .SelectMany(name => _onlyGml.Contains(name) ? [$"{name}.gml"] : new[] { $"{name}.gml", $"{name}.geojson" });

        var files = Directory
            .GetFiles(Path.Combine(AppContext.BaseDirectory, "pages"))
            .Select(Path.GetFileName)
            .Where(name => name is not ("README.md" or "types.xsd"));

        Assert.Equal(expected.Order(StringComparer.Ordinal), files.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_type_of_the_answer_is_that_of_the_Capabilities() =>
        Assert.Equal("application/geo+json", Create(GeometryPages.All["empty"].Layout).ContentType);

    [Fact]
    public void A_page_without_rows_of_a_full_table_does_not_say_that_nothing_matches()
    {
        var page = GeometryPages.With(GeometryPages.Parcels([]), layout => layout with { Next = null });

        Assert.Equal(Plain(Page.Stored("beyond-the-end.geojson")), Plain((page with { More = true }).Write(Create)));
    }

    [Fact]
    public void The_answer_of_hits_is_the_stored_file()
    {
        var output = new ExactTarget();

        Create(GeometryPages.Hits.Layout).WriteHits(3_000_000_000, output);

        Assert.Equal(Plain(Page.Stored("hits.geojson")), Plain(Page.Text(output.Written)));
    }

    [Theory]
    [MemberData(nameof(GeometryPages.HitsWithAndWithoutNext), MemberType = typeof(GeometryPages))]
    public void Hits_lead_to_the_first_page_if_it_has_rows(long matched, long start, bool given, bool written)
    {
        var address = Page.AddressOf("parcels", start);
        var page = GeometryPages.With(GeometryPages.Hits, layout =>
            layout with
            {
                StartIndex = start,
                Next = given ? address : null,
            }
        );
        var output = new ExactTarget();

        Create(page.Layout).WriteHits(matched, output);

        var root = JsonDocument.Parse(Page.Text(output.Written)).RootElement;
        Assert.Equal(matched, root.GetProperty("numberMatched").GetInt64());
        Assert.Equal(
            written ? [address] : Array.Empty<string>(),
            root.GetProperty("links").EnumerateArray().Select(link => link.GetProperty("href").GetString())
        );
    }

    [Theory]
    [MemberData(nameof(GeometryPages.SmallNumbers), MemberType = typeof(GeometryPages))]
    public void Small_projected_numbers_are_rounded(string crs, string position, string expected)
    {
        var geometry = Read(GeometryPages.Projected(crs, position)).GetProperty("features")[0].GetProperty("geometry");

        Assert.Equal($"[[{expected.Replace(' ', ',')}],[1,1]]", geometry.GetProperty("coordinates").GetRawText());
    }

    [Theory]
    [InlineData("<a href='x'>&amp;</a>")]
    [InlineData("\\\"/\r\n\t")]
    [InlineData("a\u0001\u001F\u007F\u0085\u2028\uFFFD\uFFFE\uFFFF")]
    [InlineData("İlçe \U0001F600")]
    [InlineData("NaN")] // a text, not a number
    [InlineData("null")]
    [InlineData("")]
    public void A_text_comes_back(string text) =>
        Assert.Equal(text, Value(AttributeType.Text, Encoding.UTF8.GetBytes(text)).GetString());

    [Fact]
    public void Broken_UTF8_becomes_a_replacement_character()
    {
        var value = Value(AttributeType.Text, [0x61, 0xFF, 0x62, 0xC4, 0x3C, 0xF0, 0x9F, 0x98]).GetString()!;

        Assert.Equal("a\uFFFDb\uFFFD<\uFFFD", RandomPage.Merge(value));
    }

    [Fact]
    public void A_long_text_is_not_cut_inside_a_character()
    {
        var text = string.Concat(Enumerable.Repeat("a<ğ€\r\U0001F5FA", 250_000)); // 3 MB

        var value = Value(AttributeType.Text, Encoding.UTF8.GetBytes(text)).GetString();

        Assert.True(text == value, "The text has changed."); // Assert.Equal would print 3 MB
    }

    /// <summary>Numbers and JSON are the bytes of the reader: no digit is lost, no escape is changed.</summary>
    [Theory]
    [InlineData(AttributeType.Decimal, "1234567890123456789012345678901234567890.0123456789")]
    [InlineData(AttributeType.Double, "-1e-300")]
    [InlineData(AttributeType.Json, "{ \"b\":1,\r\n\t\"b\" : [1.50, \"\\u00e9\\/<İ>\", null] }")]
    [InlineData(AttributeType.Json, "null")]
    [InlineData(AttributeType.Json, "\"text\"")]
    public void Numbers_and_JSON_are_unchanged(AttributeType type, string text) =>
        Assert.Equal(text, Value(type, Encoding.UTF8.GetBytes(text)).GetRawText());

    [Fact]
    public void An_address_is_escaped_and_the_time_has_whole_seconds()
    {
        var next = "https://maps.example/wfs?A=\"<1>\"&B=\\" + new string('x', 10_000); // a filter can be long
        var page = GeometryPages.With(GeometryPages.All["parcels"], layout =>
            layout with
            {
                Next = next,
                Time = layout.Time.AddMilliseconds(999),
            }
        );

        var root = Read(page);

        Assert.Equal(next, root.GetProperty("links")[0].GetProperty("href").GetString());
        Assert.Equal("2026-12-14T09:30:00Z", root.GetProperty("timeStamp").GetString());
    }

    [Theory]
    [InlineData(null, "7")]
    [InlineData("7", null)]
    public void A_key_without_a_value_ends_the_page(string? first, string? second)
    {
        Row[] rows = [Row.Of(["1", "1"]), Row.Of([first, second])];
        var page = Page.Of("visits", Samples.Wgs84, GeometryPages.Wgs84, ["a", "b"], [], rows);

        FeatureIdTests.AssertNoKey(Assert.Throws<WfsException>(() => page.Write(Create)), "visits");
    }

    /// <summary>The client has left, or the page is too large. The Engine must see its own exception.</summary>
    [Fact]
    public void An_end_of_the_request_comes_out_of_every_call()
    {
        var end = new OperationCanceledException("The client left.");
        var page = GeometryPages.All["multi-geometries"];
        var whole = new ExactTarget();
        Page.WriteBatch(Create(page.Layout), page.Rows, extra: false, whole);

        for (var call = 0; call < whole.Calls; call++)
        {
            var body = new ExactTarget { EndsAt = call, End = end };
            var error = Assert.Throws<OperationCanceledException>(() =>
                Page.WriteBatch(Create(page.Layout), page.Rows, extra: false, body)
            );
            Assert.Same(end, error);
        }
    }

    [Fact]
    public void Rows_cost_no_objects() => GmlValueTests.AssertNoObjects(Create);

    [Fact]
    public void Random_pages_hold_every_value()
    {
        var random = new Random(20261214);
        for (var i = 0; i < 400; i++)
        {
            var page = RandomPage.Make(random);
            var features = Read(page, rowsPerBatch: random.Next(1, 4))
                .GetProperty("features")
                .EnumerateArray()
                .ToList();

            Assert.Equal(page.Rows.Length, features.Count);
            foreach (var (feature, row) in features.Zip(page.Rows))
            {
                var keyLength = page.Layout.Layer.Facts.Key.Length;
                var key = row.Texts[..keyLength].Select(text => Encoding.UTF8.GetString(text!));
                Assert.Equal(FeatureId.Of(page.Layout.Layer, [.. key]), feature.GetProperty("id").GetString());
                Assert.Equal(
                    page.Layout.Columns.Zip(row.Texts[keyLength..], (column, text) =>
                        (column.Name, Expected(column, text))
                    ),
                    feature
                        .GetProperty("properties")
                        .EnumerateObject()
                        .Select(member => (member.Name, Actual(member.Value)))
                );
                var geometry = feature.GetProperty("geometry");
                Assert.Equal(row.Shapes.Length == 0, geometry.ValueKind == JsonValueKind.Null);
                Assert.Equal(RandomPage.Numbers(row, northFirst: false), Numbers(geometry));
            }
        }
    }

    /// <summary>The target gives at most 4,096 bytes at once.</summary>
    [Fact]
    public void Long_keys_and_JSON_arrive_whole()
    {
        var key = new string('.', 3_000); // seven characters each in the id
        var json = $"[{string.Join(", ", Enumerable.Range(0, 3_000))}]";
        var page = ValuePages.OneValue(AttributeType.Json, Encoding.UTF8.GetBytes(json), key);

        var feature = Read(page).GetProperty("features")[0];

        Assert.Equal($"samples.{key.Replace(".", "_x002E_")}", feature.GetProperty("id").GetString());
        Assert.Equal(json, feature.GetProperty("properties").GetProperty("value").GetRawText());
    }

    private static string? Expected(AttributeColumn column, byte[]? text) =>
        text is null ? null
        : column.Type == AttributeType.Text ? RandomPage.Merge(Encoding.UTF8.GetString(text))
        : Encoding.UTF8.GetString(text);

    private static string? Actual(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => RandomPage.Merge(value.GetString()!),
            _ => value.GetRawText(),
        };

    private static IEnumerable<double> Numbers(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Number => [element.GetDouble()],
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Numbers),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(member => Numbers(member.Value)),
            _ => [],
        };

    private static JsonElement Value(AttributeType type, byte[] text) =>
        Read(ValuePages.OneValue(type, text)).GetProperty("features")[0].GetProperty("properties").GetProperty("value");

    /// <summary>
    /// A writer may escape any character of a string, so each string is written again in one way. All bytes outside of
    /// strings stay.
    /// </summary>
    private static string Plain(string json)
    {
        var text = new StringBuilder();
        for (var i = 0; i < json.Length; i++)
        {
            if (json[i] != '"')
            {
                text.Append(json[i]);
                continue;
            }
            var start = i++;
            while (json[i] != '"')
            {
                i += json[i] == '\\' ? 2 : 1;
            }
            text.Append(JsonSerializer.Serialize(JsonSerializer.Deserialize<string>(json[start..(i + 1)]), _plain));
        }
        return text.ToString();
    }
}
