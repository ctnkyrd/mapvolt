using System.Xml.Linq;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Pages of GML against the stored bytes, and what a writer does at the edges of a page.</summary>
public sealed class GmlPageTests
{
    private static readonly XNamespace _gml = "http://www.opengis.net/gml/3.2";

    public static TheoryData<string> Names => [.. GeometryPages.All.Keys, .. ValuePages.All.Keys];

    private static GmlWriter Create(PageLayout layout) => new(layout);

    [Theory]
    [MemberData(nameof(Names))]
    public void A_page_is_the_stored_file(string name)
    {
        var page = GeometryPages.All.GetValueOrDefault(name) ?? ValuePages.All[name];

        page.AssertIs($"{name}.gml", Create);
    }

    [Fact]
    public void The_type_of_the_answer_is_that_of_the_Capabilities() =>
        Assert.Equal("application/gml+xml; version=3.2", Create(GeometryPages.All["empty"].Layout).ContentType);

    /// <summary>COUNT=0 on a full table. Nobody knows how many rows match, and the same request again is no next page.</summary>
    [Fact]
    public void A_page_without_rows_of_a_full_table_does_not_say_that_nothing_matches()
    {
        var page = GeometryPages.With(GeometryPages.Parcels([]), layout => layout with { Next = null });

        Assert.Equal(Page.Stored("beyond-the-end.gml"), (page with { More = true }).Write(Create));
    }

    [Fact]
    public void The_answer_of_hits_is_the_stored_file()
    {
        var output = new ExactTarget();

        Create(GeometryPages.Hits.Layout).WriteHits(3_000_000_000, output);

        Assert.Equal(Page.Stored("hits.gml"), Page.Text(output.Written));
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

        var root = XDocument.Parse(Page.Text(output.Written)).Root!;
        Assert.Equal($"{matched}", (string?)root.Attribute("numberMatched"));
        Assert.Equal(written ? address : null, (string?)root.Attribute("next"));
    }

    /// <summary>The head of a page in the middle has both addresses, in this order. Without one nothing is left of it.</summary>
    [Fact]
    public void The_page_before_stands_after_the_next_one_and_only_if_it_has_an_address()
    {
        const string before = " previous=\"https://maps.example/before\"";
        var parcels = GeometryPages.All["parcels"];
        var middle = GeometryPages.With(parcels, layout => layout with { Previous = "https://maps.example/before" });
        var last = GeometryPages.With(GeometryPages.All["last-page"], layout => layout with { Previous = null });

        Assert.Equal(
            Page.Stored("parcels.gml").Replace("STARTINDEX=2\">", $"STARTINDEX=2\"{before}>"),
            middle.Write(Create)
        );
        Assert.DoesNotContain("previous", last.Write(Create));
    }

    [Fact]
    public void Addresses_and_the_namespace_are_escaped_and_the_time_has_whole_seconds()
    {
        const string ns = "https://maps.example/types?a=1&b=<\"2\">";
        // A filter in the address can make it long.
        var next = "https://maps.example/wfs?A=\"<1>\"&B=%26amp;" + new string('x', 10_000);
        var previous = next + "&C=\"2\"";
        var page = GeometryPages.With(GeometryPages.All["parcels"], layout =>
            layout with
            {
                Namespace = ns,
                Next = next,
                Previous = previous,
                Time = layout.Time.AddMilliseconds(999),
            }
        );

        var root = XDocument.Parse(page.Write(Create)).Root!;

        Assert.Equal(2, root.Elements().Elements(XName.Get("parcels", ns)).Count());
        Assert.Equal(next, (string?)root.Attribute("next"));
        Assert.Equal(previous, (string?)root.Attribute("previous"));
        Assert.Equal("2026-12-14T09:30:00Z", (string?)root.Attribute("timeStamp"));
        Assert.StartsWith(ns + " https://", (string?)root.Attribute(SchemaRules.XsiNs + "schemaLocation"));
    }

    /// <summary>Rounded to 9 and 4 decimals, always in plain digits: an exponent is only for stored numbers.</summary>
    [Theory]
    [MemberData(nameof(GeometryPages.SmallNumbers), MemberType = typeof(GeometryPages))]
    public void Small_projected_numbers_are_rounded(string crs, string position, string expected)
    {
        var xml = XDocument.Parse(GeometryPages.Projected(crs, position).Write(Create));

        Assert.Equal($"{expected} 1 1", xml.Descendants(_gml + "posList").Single().Value);
    }

    /// <summary>The second row has no key. A page that loses a row would look complete, so it ends.</summary>
    [Theory]
    [InlineData(null, "7")]
    [InlineData("7", null)]
    public void A_key_without_a_value_ends_the_page(string? first, string? second)
    {
        var page = Page.Of(
            "visits",
            Samples.Wgs84,
            GeometryPages.Wgs84,
            ["a", "b"],
            [],
            [Row.Of(["1", "1"]), Row.Of([first, second])]
        );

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
            Assert.Same(
                end,
                Assert.Throws<OperationCanceledException>(() =>
                    Page.WriteBatch(Create(page.Layout), page.Rows, extra: false, body)
                )
            );
        }
        var closed = new ExactTarget { EndsAt = 0, End = end };
        Assert.Same(end, Assert.Throws<OperationCanceledException>(() => Create(page.Layout).WriteEnd(false, closed)));
        Assert.Same(
            end,
            Assert.Throws<OperationCanceledException>(() => Create(page.Layout).WriteHead(0, false, closed))
        );
    }

    /// <summary>No projection should give such a number. If one does, no page is better than a wrong place.</summary>
    [Theory]
    [InlineData("EPSG:4326", "NaN 1")]
    [InlineData("EPSG:4326", "1 Infinity")]
    [InlineData("EPSG:3857", "-Infinity 1")]
    public void A_projected_number_without_a_place_is_an_error(string crs, string position)
    {
        var page = GeometryPages.Projected(crs, position);

        Assert.ThrowsAny<Exception>(() => page.Write(Create));
        Assert.ThrowsAny<Exception>(() => page.Write(layout => new GeoJsonWriter(layout)));
    }
}
