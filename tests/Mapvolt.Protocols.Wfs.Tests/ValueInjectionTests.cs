using System.Text;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.ValueAnswers;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Whoever writes rows cannot change the page around a value, whatever text a typed column holds after its type
/// changed, and such values cost no object. That values which fit come out as before is the work of the stored pages
/// in <see cref="GeoJsonPageTests"/> and <see cref="GmlPageTests"/>, and of their Rows_cost_no_objects.
/// </summary>
public sealed class ValueInjectionTests
{
    private static readonly string[] _hostile =
    [
        "1,\"admin\":true",
        "1},\"x\":{\"y\":1",
        "true}]}",
        "null,\"id\":\"x\"",
        "0]}],\"type\":\"FeatureCollection\"",
        "\"",
        "\\",
        "1e5,\"a\":1",
        "NaN,\"a\":1",
        "Infinity}}",
    ];

    public static IEnumerable<TheoryDataRow<AttributeType, string>> Hostile =>
        Checked.SelectMany(type => _hostile.Select(text => new TheoryDataRow<AttributeType, string>(type, text)));

    /// <summary>The page parses, has one feature with its own id, and that feature holds only the column value.</summary>
    [Theory]
    [MemberData(nameof(Hostile))]
    public void A_value_cannot_add_members_or_features_to_the_page(AttributeType type, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);

        GeoJson(type, bytes);
        Gml(type, bytes);
    }

    /// <summary>
    /// Values that do not fit cost no object either: no text, no parsed number and no exception for each of them.
    /// </summary>
    [Fact]
    public void Values_that_do_not_fit_cost_no_objects()
    {
        AttributeType[] types =
        [
            AttributeType.Boolean,
            AttributeType.Int32,
            AttributeType.Int64,
            AttributeType.Decimal,
            AttributeType.Double,
            AttributeType.Date,
            AttributeType.Instant,
        ];
        var page = Rows([.. types.Select((type, i) => new AttributeColumn($"c{i}", type))], "1,\"x\":2");

        AssertNoObjects(page, layout => new GeoJsonWriter(layout));
        AssertNoObjects(page, layout => new GmlWriter(layout));
    }

    /// <summary>The check stops at the first level too deep. It throws nothing and keeps nothing for the rest.</summary>
    [Fact]
    public void JSON_far_too_deep_costs_no_objects()
    {
        var page = Rows(
            [new AttributeColumn("c", AttributeType.Json)],
            new string('[', 5_000) + new string(']', 5_000)
        );

        AssertNoObjects(page, layout => new GeoJsonWriter(layout));
        AssertNoObjects(page, layout => new GmlWriter(layout));
    }

    /// <summary>1,024 rows, all columns holding the same text, each row with its own polygon.</summary>
    private static Page Rows(AttributeColumn[] columns, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Row[] rows =
        [
            .. Enumerable
                .Range(0, 1_024)
                .Select(i => new Row(
                    [Encoding.UTF8.GetBytes($"{i}"), .. columns.Select(_ => bytes)],
                    [Shape.Polygon($"{i}.5 1, 2 1, 2 2")]
                )),
        ];
        return Page.Of("samples", Samples.Wgs84, GeometryPages.Wgs84, ["id"], columns, rows);
    }

    /// <summary>As <see cref="GmlValueTests.AssertNoObjects"/>: the second batch of a page, at most 8 bytes per row.</summary>
    private static void AssertNoObjects(Page page, Func<PageLayout, IFeatureWriter> create)
    {
        using var chunk = FakeChunk.Of(page.Rows);
        using var batch = new FakeBatch(page.Rows);
        var writer = create(page.Layout);
        var body = new ExactTarget(capacity: 64 << 20);
        writer.WriteBatch(chunk, page.Rows.Length, batch, batch.Answer, body);
        Assert.InRange(body.Written.Length, 1, 30 << 20); // the second batch fits too

        var before = GC.GetAllocatedBytesForCurrentThread();
        writer.WriteBatch(chunk, page.Rows.Length, batch, batch.Answer, body);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(bytes, 0, page.Rows.Length * 8); // the smallest object takes 24 bytes
    }
}
