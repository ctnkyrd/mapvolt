using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Test 11: the filters that QGIS 3.44.16, GDAL 3.13.3 and OWSLib 0.36.0 sent. See filters/README.md.</summary>
public sealed class RecordedFilterTests
{
    private const string QgisBox = "PlacedBox(EPSG:3857, 3223820 5011900 3224540 5012300)";
    private const string PlacesBox = "PlacedBox(EPSG:4326, 28.9 40.9 29.1 41.1)";

    [Theory]
    [InlineData("qgis-subset-eq-text", "parcels", "Equal(kind, 'konut')")]
    [InlineData(
        "qgis-replay-cat-one-off-box",
        "parcels",
        $"AllOf({QgisBox}, AnyOf(kind, ['konut', 'sanayi', 'tarım']))"
    )]
    [InlineData("qgis-replay-cat-default-on", "parcels", "Or(Not(Equal(kind, 'ticari')), IsNull(kind))")]
    [InlineData(
        "qgis-subset-in-null-box",
        "parcels",
        $"AllOf({QgisBox}, Or(Not(AnyOf(kind, ['konut', 'ticari'])), IsNull(kind)))"
    )]
    [InlineData(
        "qgis-replay-rules-two-nobox",
        "parcels",
        "Or(Greater(floors, 3), AllOf(Equal(kind, 'konut'), Less(area, '200')))"
    )]
    [InlineData("qgis-subset-ilike", "parcels", "Like(ad, 'ç%', false)")]
    [InlineData("qgis-subset-like-escaped", "parcels", @"Like(ad, 'Gazi 50\%\_a', true)")]
    [InlineData("qgis-subset-date-box", "parcels", $"AllOf({QgisBox}, GreaterOrEqual(built, '2020-01-01'))")]
    [InlineData("qgis-subset-datetime-space", "parcels", "Greater(updated, '2026-01-01 10:30:00')")]
    [InlineData("qgis-subset-odd-name", "parcels", "Equal(İlçe Sınırı, 'Tuzla')")]
    [InlineData(
        "qgis-subset-places-box",
        "places",
        "AllOf(PlacedBox(EPSG:4326, 28.82 40.9 29.18 41.1), Equal(name, 'Taksim'))"
    )]
    [InlineData("qgis-subset-eq-quote", "parcels", "Equal(ad, 'O'Brien \"x\" & <y>')")]
    [InlineData("qgis-subset-text-number-unquoted", "parcels", "Equal(code, '101')")]
    [InlineData("gdal313-where-eq-text", "parcels", "Equal(kind, 'konut')")]
    [InlineData("gdal313-where-in-8", "parcels", "AnyOf(floors, [0, 1, 2, 3, 4, 5, 6, 7])")]
    [InlineData("gdal313-where-not-in", "parcels", "Not(AnyOf(kind, ['konut', 'ticari']))")]
    [InlineData("gdal313-where-like-star", "parcels", "AllOf(Like(ad, '*ı*', true), Like(ad, 'I_ık%', true))")]
    [InlineData(
        "gdal313-where-and-or",
        "parcels",
        "AllOf(Or(Equal(kind, 'konut'), Greater(floors, 4)), Not(Less(area, '100')))"
    )]
    [InlineData("gdal313-where-is-not-null", "parcels", "Not(IsNull(kind))")]
    [InlineData("gdal313-where-odd-name", "parcels", "Equal(İlçe Sınırı, 'Tuzla')")]
    [InlineData("gdal313-where-eq-quote", "parcels", "Equal(ad, 'O'Brien \"x\" & <y>')")]
    [InlineData("gdal313-where-date", "parcels", "GreaterOrEqual(built, '2020-01-01T00:00:00')")]
    [InlineData("gdal313-where-datetime-z", "parcels", "LessOrEqual(updated, '2026-12-14T10:00:00Z')")]
    [InlineData("gdal313-sql-join", "parcels", "Equal(id, 1)")]
    [InlineData(
        "gdal313-where-spat",
        "parcels",
        "AllOf(Equal(kind, 'konut'), PlacedBox(EPSG:3857, 3224000 5012000 3225000 5013000))"
    )]
    [InlineData("gdal313-spat-places", "places", PlacesBox)]
    [InlineData("owslib-filter-between", "parcels", "AllOf(GreaterOrEqual(floors, 2), LessOrEqual(floors, 5))")]
    [InlineData("owslib-filter-eq-turkish", "parcels", "Equal(ad, 'Çamlıca Parseli')")]
    [InlineData("owslib-filter-like-ci", "parcels", "Like(ad, 'ç%', false)")]
    public void Each_recording_gives_its_tree(string file, string layer, string expected) =>
        Assert.Equal(expected, Tree(Recorded(file), layer));

    /// <summary>GDAL with -t_srs and SRSNAME in the address writes the box in the order of the table.</summary>
    [Fact]
    public void A_box_without_srsName_counts_with_the_SRSNAME_of_the_table() =>
        Assert.Equal(PlacesBox, Tree(Recorded("gdal313-spat-places-t-srs-4326"), "places", Urn4326));

    [Theory]
    [InlineData("qgis-subset-fn-upper-like", "Function")]
    [InlineData("qgis-replay-cat-expression", "Function")]
    [InlineData("qgis-subset-arith", "Add")]
    [InlineData("qgis-subset-spatial-intersects", "Intersects")]
    public void What_the_server_cannot_do_is_refused_by_name(string file, string element) =>
        AssertIs(NotSupported, Unsupported(element), Refused(Recorded(file)));

    [Fact]
    public void One_equals_one_is_refused() =>
        AssertIs(NotSupported, TwoLiterals("PropertyIsEqualTo"), Refused(Recorded("qgis-subset-true")));

    /// <summary>GDAL with -t_srs writes the box in the CRS of SRSNAME, but without srsName and in the table's order.</summary>
    [Theory]
    [InlineData("gdal313-spat-t-srs", "parcels")]
    [InlineData("gdal313-spat-places-t-srs", "places")]
    public void A_box_without_srsName_and_another_SRSNAME_is_refused(string file, string layer) =>
        AssertIs(
            Invalid,
            NoSrsName(layer, layer == "parcels" ? Urn4326.Name : Urn3857.Name),
            Refused(Recorded(file), layer, layer == "parcels" ? Urn4326 : Urn3857)
        );

    [Fact]
    public void The_bounding_box_of_OWSLib_is_no_geometry() =>
        AssertIs(Invalid, OnlyGeometry("parcels"), Refused(Recorded("owslib-filter-bbox")));

    public static string Recorded(string name) => Page.Stored($"{name}.xml", "filters");
}
