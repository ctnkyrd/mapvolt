using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Filters;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Test 19: the box of a filter on a table with north first (places) and one with east first (parcels).</summary>
public sealed class FilterBoxTests
{
    private const string Urn = "urn:ogc:def:crs:EPSG::";
    private const string Http = "http://www.opengis.net/def/crs/EPSG/0/";

    [Theory]
    [InlineData(Urn + "4326", "EPSG:4326", true)]
    [InlineData(Http + "4326", "EPSG:4326", true)]
    [InlineData("EPSG:4326", "EPSG:4326", false)]
    [InlineData("http://www.opengis.net/gml/srs/epsg.xml#4326", "EPSG:4326", false)]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", "CRS:84", false)]
    [InlineData("http://www.opengis.net/def/crs/OGC/1.3/CRS84", "CRS:84", false)]
    [InlineData("OGC:CRS84", "CRS:84", false)]
    [InlineData("CRS:84", "CRS:84", false)]
    [InlineData(Urn + "3857", "EPSG:3857", false)]
    [InlineData("EPSG:3857", "EPSG:3857", false)]
    public void Each_name_of_a_CRS_gives_a_box_east_first_whatever_SRSNAME_says(
        string srsName,
        string id,
        bool northFirst
    )
    {
        var (lower, upper) = northFirst ? ("40.9 28.9", "41.1 29.1") : ("28.9 40.9", "29.1 41.1");
        foreach (var layer in new[] { "parcels", "places" })
        {
            foreach (var requested in new[] { null, Urn4326, Urn3857 })
            {
                Assert.Equal(East(id), Of(Bbox(srsName, lower, upper), layer, requested));
            }
        }
    }

    [Theory]
    [InlineData("EPSG:2320")]
    [InlineData("EPSG:5254")]
    [InlineData("epsg:4326")]
    [InlineData(Urn + "4326 ")]
    [InlineData("")]
    public void A_CRS_that_is_not_offered_is_refused(string srsName) => RefusedOf(Bbox(srsName, "1 2", "3 4"));

    [Theory]
    [InlineData("1 2", "1 2", "1 2 1 2")]
    [InlineData("\n 1\t 2 ", "1e3  4", "1 2 1000 4")]
    [InlineData("-3 -4", "0 0", "-3 -4 0 0")]
    public void A_box_may_be_a_point_or_a_line(string lower, string upper, string numbers) =>
        Assert.Equal($"PlacedBox(EPSG:3857, {numbers})", Of(Bbox("EPSG:3857", lower, upper)));

    [Theory]
    [InlineData("EPSG:3857", "1 2 3", "4 5")]
    [InlineData("EPSG:3857", "1", "4 5")]
    [InlineData("EPSG:3857", "", "4 5")]
    [InlineData("EPSG:3857", "1 2", "a 5")]
    [InlineData("EPSG:3857", "1,2", "4,5")]
    [InlineData("EPSG:3857", "NaN 2", "4 5")]
    [InlineData("EPSG:3857", "1 2", "Infinity 5")]
    [InlineData("EPSG:3857", "1 2", "1e400 5")]
    [InlineData("EPSG:3857", "4 2", "1 5")]
    [InlineData("EPSG:3857", "1 5", "4 2")]
    [InlineData("EPSG:4326", "179 0", "-179 1")]
    [InlineData(Urn + "4326", "41 28", "40 29")]
    public void A_corner_needs_two_finite_numbers_and_the_minimum_first(string srsName, string lower, string upper) =>
        RefusedOf(Bbox(srsName, lower, upper));

    [Theory]
    [InlineData("<gml:Envelope srsName=\"EPSG:3857\"><gml:lowerCorner>1 2</gml:lowerCorner></gml:Envelope>")]
    [InlineData(
        "<gml:Envelope srsName=\"EPSG:3857\"><gml:upperCorner>3 4</gml:upperCorner><gml:lowerCorner>1 2</gml:lowerCorner><gml:upperCorner>3 4</gml:upperCorner></gml:Envelope>"
    )]
    [InlineData(
        "<gml:Envelope srsName=\"EPSG:3857\"><gml:lowerCorner>1 2</gml:lowerCorner><gml:lowerCorner>0 0</gml:lowerCorner><gml:upperCorner>3 4</gml:upperCorner></gml:Envelope>"
    )]
    [InlineData("<gml:Envelope srsName=\"EPSG:3857\"/>")]
    [InlineData("")]
    public void An_Envelope_without_its_corners_is_refused(string envelope) =>
        RefusedOf($"<fes:BBOX><fes:ValueReference>geom</fes:ValueReference>{envelope}</fes:BBOX>");

    [Theory]
    [InlineData("parcels", "geom")]
    [InlineData("parcels", "mapvolt:geom")]
    [InlineData("parcels", null)]
    [InlineData("places", "geom")]
    public void BBOX_tests_the_geometry(string layer, string? property) =>
        Assert.Equal(East("EPSG:3857"), Of(Bbox("EPSG:3857", "28.9 40.9", "29.1 41.1", property), layer));

    [Theory]
    [InlineData("parcels", "kind")]
    [InlineData("parcels", "owner")]
    [InlineData("parcels", "Geom")]
    [InlineData("parcels", "ows:BoundingBox")]
    [InlineData("places", "name")]
    public void BBOX_of_another_name_is_refused(string layer, string property) =>
        AssertIs(Invalid, OnlyGeometry(layer), RefusedOf(Bbox("EPSG:3857", "1 2", "3 4", property), layer));

    /// <summary>Without srsName the numbers count in the CRS of the table, if SRSNAME is missing or names it in the same order.</summary>
    [Theory]
    [InlineData("places", null, true)]
    [InlineData("places", Urn + "4326", true)]
    [InlineData("places", Http + "4326", true)]
    [InlineData("places", "EPSG:4326", false)]
    [InlineData("places", "CRS:84", false)]
    [InlineData("places", Urn + "3857", false)]
    [InlineData("parcels", null, true)]
    [InlineData("parcels", Urn + "3857", true)]
    [InlineData("parcels", "EPSG:3857", true)]
    [InlineData("parcels", Urn + "4326", false)]
    [InlineData("parcels", "CRS:84", false)]
    public void A_box_without_srsName(string layer, string? requested, bool accepted)
    {
        var answer = requested switch
        {
            null => null,
            Urn + "4326" or Http + "4326" => new AnswerCrs(Wgs84, requested, true),
            "EPSG:4326" => new AnswerCrs(Wgs84, requested, false),
            "CRS:84" => new AnswerCrs(GeometryPages.Crs84, requested, false),
            _ => new AnswerCrs(Mercator, requested, false),
        };
        var (lower, upper, id) =
            layer == "places" ? ("40.9 28.9", "41.1 29.1", "EPSG:4326") : ("28.9 40.9", "29.1 41.1", "EPSG:3857");

        if (accepted)
        {
            Assert.Equal(East(id), Of(Bbox(null, lower, upper), layer, answer));
        }
        else
        {
            AssertIs(Invalid, NoSrsName(layer, requested!), RefusedOf(Bbox(null, lower, upper), layer, answer));
        }
    }

    [Fact]
    public async Task Each_box_is_replaced_in_its_place()
    {
        var tree = Read(
            Wrap(
                $"<fes:Or>{Bbox("EPSG:3857", "1 2", "3 4")}<fes:And>{Compare("PropertyIsEqualTo", "kind", "a")}<fes:Not>{Bbox("EPSG:4326", "5 6", "7 8")}</fes:Not></fes:And></fes:Or>"
            )
        );
        var asked = new List<string>();

        var replaced = await PlacedBox.ReplaceAllAsync(tree, box =>
        {
            asked.Add(Text(box));
            return ValueTask.FromResult<Box?>(box.Crs.Id == "EPSG:3857" ? new Box(10, 20, 30, 40) : null);
        });

        Assert.Equal(new[] { "PlacedBox(EPSG:3857, 1 2 3 4)", "PlacedBox(EPSG:4326, 5 6 7 8)" }, asked.Order());
        Assert.Equal("Or(InBox(10 20 30 40), AllOf(Equal(kind, 'a'), Not(Or())))", Text(replaced));
    }

    [Fact]
    public async Task A_tree_without_a_box_stays_and_a_box_alone_is_replaced()
    {
        var tree = Read(Wrap($"<fes:Not>{Compare("PropertyIsEqualTo", "kind", "a")}</fes:Not>"));
        Assert.Equal(
            "Not(Equal(kind, 'a'))",
            Text(await PlacedBox.ReplaceAllAsync(tree, _ => throw new InvalidOperationException("No box was sent.")))
        );

        var box = Read(Wrap(Bbox("EPSG:3857", "1 2", "3 4")));
        Assert.Equal(
            "InBox(5 6 7 8)",
            Text(await PlacedBox.ReplaceAllAsync(box, _ => ValueTask.FromResult<Box?>(new Box(5, 6, 7, 8))))
        );
        Assert.Equal("Or()", Text(await PlacedBox.ReplaceAllAsync(box, _ => ValueTask.FromResult<Box?>(null))));
    }

    private static string East(string id) => $"PlacedBox({id}, 28.9 40.9 29.1 41.1)";

    private static string Bbox(string? srsName, string lower, string upper, string? property = "geom") =>
        "<fes:BBOX>"
        + (property is null ? "" : $"<fes:ValueReference>{property}</fes:ValueReference>")
        + $"<gml:Envelope{(srsName is null ? "" : $" srsName=\"{srsName}\"")}>"
        + $"<gml:lowerCorner>{lower}</gml:lowerCorner><gml:upperCorner>{upper}</gml:upperCorner></gml:Envelope></fes:BBOX>";
}
