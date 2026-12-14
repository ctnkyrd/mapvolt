using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// The rows behind the stored pages about shapes, names of systems, numbers and the head. The expected bytes were
/// written by hand from the standards, never by a writer; pages/README.md says what each page shows.
/// </summary>
internal static class GeometryPages
{
    public static readonly Crs Crs84 = Samples.Wgs84 with { Id = "CRS:84", NorthFirst = false };

    public static readonly AnswerCrs Wgs84 = new(Samples.Wgs84, "urn:ogc:def:crs:EPSG::4326", true);
    public static readonly AnswerCrs Mercator = new(Samples.Mercator, "urn:ogc:def:crs:EPSG::3857", false);

    private static readonly AttributeColumn[] _parcelColumns =
    [
        new("id", AttributeType.Int32),
        new("2nd", AttributeType.Text),
    ];

    private static readonly Row[] _parcels =
    [
        Row.Of(["1", "1", "a < b"], Shape.Polygon("32.25 39.5, 32.5 39.5, 32.5 39.75, 32.25 39.5")),
        Row.Of(["2", "2", null]),
    ];

    public static readonly Dictionary<string, Page> All = new()
    {
        ["parcels"] = Parcels(_parcels) with { More = true },
        ["without-geometry"] = With(Parcels(_parcels), layout => layout with { HasGeometry = false }),
        ["last-page"] = With(Parcels(_parcels), layout =>
            layout with
            {
                StartIndex = 20_000,
                Previous = Page.AddressOf("parcels", 19_998),
            }
        ),
        ["empty"] = Parcels([]),
        ["beyond-the-end"] = With(Parcels([]), layout => layout with { StartIndex = 50_000 }),
        ["single-geometries"] = Shapes(
            Mercator,
            multi: false,
            ("point", [Shape.Point("3590000.5 4790000.25")]),
            ("line", [Shape.Line("0 0, 10 20, 30 20")]),
            ("polygon with a hole", [Shape.Polygon("0 0, 10 0, 10 10, 0 10, 0 0 / 2 2, 2 4, 4 4, 4 2, 2 2")]),
            ("two points", [Shape.Point("1 2", "3 4")]),
            ("two lines", [Shape.Line("0 0, 5 6", "10 0, 10 5, 15 5")]),
            (
                "two polygons",
                [Shape.Polygon("20 0, 30 0, 30 10, 20 0", "40 0, 60 0, 60 20, 40 20, 40 0 / 45 5, 45 10, 50 10, 45 5")]
            ),
            ("nothing", [])
        ),
        ["multi-geometries"] = Shapes(
            Wgs84,
            multi: true,
            ("one point", [Shape.Point("32.5 39.25")]),
            ("one line", [Shape.Line("32 39, 33 40")]),
            ("one polygon", [Shape.Polygon("32 39, 33 39, 33 40, 32 39")]),
            (
                "points, a line and a polygon",
                [
                    Shape.Point("1 2", "3 4"),
                    Shape.Line("5 6, 7 8"),
                    Shape.Polygon("10 20, 14 20, 14 24, 10 24, 10 20 / 11 21, 11 22, 12 22, 11 21"),
                ]
            ),
            (
                "a line and two polygons",
                [Shape.Line("5 6, 7 8"), Shape.Polygon("0 10, 1 10, 1 11, 0 10", "2 10, 3 10, 3 11, 2 10")]
            ),
            ("nothing", [])
        ),
        ["crs-4326-urn"] = Place(Wgs84),
        ["crs-4326-http"] = Place(Wgs84 with { Name = "http://www.opengis.net/def/crs/EPSG/0/4326" }),
        ["crs-4326-short"] = Place(new(Samples.Wgs84, "EPSG:4326", false)),
        ["crs-4326-old"] = Place(new(Samples.Wgs84, "http://www.opengis.net/gml/srs/epsg.xml#4326", false)),
        ["crs-84-urn"] = Place(new(Crs84, "urn:ogc:def:crs:OGC:1.3:CRS84", false)),
        ["crs-84-http"] = Place(new(Crs84, "http://www.opengis.net/def/crs/OGC/1.3/CRS84", false)),
        ["crs-84-short"] = Place(new(Crs84, "CRS:84", false)),
        ["crs-84-ogc"] = Place(new(Crs84, "OGC:CRS84", false)),
        ["crs-5254-urn"] = Place(
            new(Samples.Tm30, "urn:ogc:def:crs:EPSG::5254", true),
            "512345.67891234 4376543.2100004"
        ),
        ["crs-5254-short"] = Place(new(Samples.Tm30, "EPSG:5254", false), "512345.67891234 4376543.2100004"),
        ["numbers-stored"] = Track(
            Samples.Mercator,
            Mercator,
            "0.1 0.30000000000000004, 1E-05 -0.5, 3590753.123456789 20037508.342789244, 1000000000 0"
        ),
        ["numbers-degrees"] = Track(
            Samples.Mercator,
            Wgs84,
            "32.1234567894 39.1234567896, 27.00000000004 36.1999999999996, -0.0000000002 -0.5, 179.9999999999 89.5"
        ),
        ["numbers-metres"] = Track(
            Samples.Wgs84,
            Mercator,
            "4321.50000001 3215000.00002, -0.00004 2.99996, 20037508.342789244 -20037508.342789244, 1000000000 12.34564"
        ),
    };

    /// <summary>The address is that of the first page: the request without RESULTTYPE, with its own STARTINDEX.</summary>
    public static Page Hits =>
        With(Parcels([]), layout => layout with { StartIndex = 5, Next = Page.AddressOf("parcels", 5) });

    /// <summary>Answers of hits. The address is written if it leads to a page that is not empty.</summary>
    public static TheoryData<long, long, bool, bool> HitsWithAndWithoutNext =>
        new()
        {
            // matched, STARTINDEX, the handler gives an address, the answer has it
            { 0, 0, true, false },
            { 1, 0, true, true },
            { 4, 5, true, false },
            { 5, 5, true, false },
            { 6, 5, true, true },
            { 6, 0, false, false },
        };

    /// <summary>The CRS of the answer, a projected position, and its text: rounded, and never with an exponent.</summary>
    public static TheoryData<string, string, string> SmallNumbers =>
        new()
        {
            { "EPSG:4326", "0.0000100004 0.0000000016", "0.00001 0.000000002" },
            { "EPSG:4326", "-0.0000100004 -0.0000000004", "-0.00001 0" },
            { "EPSG:3857", "0.00014 -0.00006", "0.0001 -0.0001" },
        };

    /// <summary>A line from such a position to 1 1, east first in both systems.</summary>
    public static Page Projected(string crs, string position) =>
        crs == "EPSG:4326"
            ? Track(Samples.Mercator, new(Samples.Wgs84, crs, false), $"{position}, 1 1")
            : Track(Samples.Wgs84, Mercator, $"{position}, 1 1");

    public static Page With(Page page, Func<PageLayout, PageLayout> change) =>
        page with
        {
            Layout = change(page.Layout),
        };

    public static Page Parcels(Row[] rows) =>
        Page.Of("parcels", Samples.Mercator, Wgs84, ["id"], _parcelColumns, rows, multi: false);

    private static Page Shapes(AnswerCrs crs, bool multi, params (string Kind, Shape[] Shapes)[] rows) =>
        Page.Of(
            "shapes",
            crs.Crs,
            crs,
            ["id"],
            [new("kind", AttributeType.Text)],
            [.. rows.Select((row, i) => Row.Of([$"{i + 1}", row.Kind], row.Shapes))],
            multi
        );

    /// <summary>One point of a table in EPSG:4326.</summary>
    private static Page Place(AnswerCrs crs, string position = "32.123456789012 39.5") =>
        Page.Of(
            "places",
            Samples.Wgs84,
            crs,
            ["id"],
            [new("name", AttributeType.Text)],
            [Row.Of(["1", "Ankara"], Shape.Point(position))],
            multi: false
        );

    /// <summary>One line. Its numbers are those of the table, or fresh from the projection.</summary>
    public static Page Track(Crs table, AnswerCrs answer, string line) =>
        Page.Of("tracks", table, answer, ["id"], [], [Row.Of(["1"], Shape.Line(line))], multi: false);
}
