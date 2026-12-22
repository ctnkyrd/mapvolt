using System.Net;
using System.Xml.Linq;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Criterion 6 in degrees (section 5): the maps of <see cref="Criterion06_GetMapTests"/> in EPSG:4326 and CRS:84. A box
/// with exchanged axes lies in another country, so a mistake in the order gives an empty picture here.
/// </summary>
[Trait("Criterion", "6")]
public sealed class Criterion06_GeographicMapTests(TestDatabase database, Criterion06_GeographicMapTests.City city)
    : IClassFixture<Criterion06_GeographicMapTests.City>
{
    private const string Red = "#d02010";
    private const string Fill = "styles: { default: { rules: [ { fill: \"#d02010\" } ] } }";

    private static readonly string Layers = $$"""
          compass: { source: city, table: mapvolt_acceptance.compass, extent: [{{MapQuery.HomeBox}}], {{Fill}} }
          degrees: { source: city, table: mapvolt_acceptance.compass_degrees, {{Fill}} }
          wide_metres: { source: city, table: mapvolt_acceptance.wide_metres, {{Fill}} }
          wide_degrees: { source: city, table: mapvolt_acceptance.wide_degrees, {{Fill}} }
        """;

    public sealed class City() : SharedServer(Documents.WithLayers(Layers));

    /// <summary>Version, system, and whether north is the first axis: OGC 06-042, 6.7.4 and annex B, OGC 01-068r3, 6.5.5.1.</summary>
    public static TheoryData<string, string, bool> Systems =>
        new()
        {
            { "1.3.0", "EPSG:4326", true },
            { "1.3.0", "CRS:84", false },
            { "1.1.1", "EPSG:4326", false },
        };

    /// <summary>The home box, by ST_Transform of PostGIS 3.7.0 with PROJ 9.9.0: west, south, east, north.</summary>
    private static readonly double[] _home = [32.339350228303, 39.544712179451, 32.34164991543, 39.546485509856];

    /// <summary>
    /// In so small a box the rows of a map in degrees are those of the map in EPSG:3857 to 0.001 px. By hand: the upper
    /// edge of the first square, 39.546374678034, is in row (39.546485509856 - 39.546374678034) x 256 /
    /// (39.546485509856 - 39.544712179451) = 16.000.
    /// </summary>
    [Theory]
    [MemberData(nameof(Systems))]
    public async Task The_shapes_lie_where_the_map_in_metres_has_them(string version, string crs, bool northFirst)
    {
        var server = await city.GetAsync(database);
        foreach (var layer in new[] { "compass", "degrees" }) // stored in EPSG:3857 and in EPSG:4326
        {
            var query = InDegrees(layer, version, crs, northFirst, _home);

            Compass().AssertEqualTo(await server.GetMapAsync(query));
        }
    }

    /// <summary>
    /// A degree has the same number of pixels everywhere in the picture. In a picture that was drawn in EPSG:3857 and
    /// only named otherwise, the shapes lie in other rows.
    /// </summary>
    [Theory]
    [MemberData(nameof(Systems))]
    public async Task A_wide_map_has_rows_of_equal_degrees(string version, string crs, bool northFirst)
    {
        var server = await city.GetAsync(database);
        // The whole world, more than the world, and a part of it: west, south, east, north, pixels for a degree.
        foreach (
            var (west, south, east, north, scale) in new[]
            {
                (-180, -90, 180, 90, 2),
                (-190, -100, 190, 100, 2),
                (20, 30, 52, 46, 16),
            }
        )
        {
            var (width, height) = ((east - west) * scale, (north - south) * scale);
            var expected = new ExpectedPicture(width: width, height: height);
            Paint(24, 40, 28, 44);
            Paint(40, 32, 48, 34);
            await AssertAsync("wide_metres");
            Paint(100, 86, 110, 89); // EPSG:3857 ends at 85.05 degrees, this map does not
            await AssertAsync("wide_degrees");

            void Paint(int w, int s, int e, int n)
            {
                var (left, right) = ((w - west) * scale, (e - west) * scale);
                var (top, bottom) = ((north - n) * scale, (north - s) * scale);
                expected.Fill(left, top, right, bottom, Red).IgnoreEdges(left, top, right, bottom);
            }

            async Task AssertAsync(string layer)
            {
                var query = InDegrees(layer, version, crs, northFirst, west, south, east, north);
                expected.AssertEqualTo(await server.GetMapAsync(query.Size(width, height)));
            }
        }
    }

    /// <summary>What a client does that knows only the document: name and four numbers of a BoundingBox go into a map.</summary>
    [Theory]
    [InlineData("1.3.0", "CRS", new[] { "EPSG:3857", "EPSG:4326", "CRS:84" })]
    [InlineData("1.1.1", "SRS", new[] { "EPSG:3857", "EPSG:4326" })]
    public async Task Every_box_of_the_capabilities_gives_the_same_map(string version, string name, string[] systems)
    {
        var server = await city.GetAsync(database);
        using var answer = await server.Client.GetAsync(
            $"/wms?SERVICE=WMS&VERSION={version}&REQUEST=GetCapabilities",
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var layer = (await Wms.ReadDocumentAsync(answer))
            .Descendants()
            .Single(e => e.Name.LocalName == "Layer" && Children(e, "Name").Any(n => n.Value == "compass"));

        var boxes = Children(layer, "BoundingBox").ToArray();

        Assert.Equal(systems, boxes.Select(box => (string?)box.Attribute(name)));
        foreach (var box in boxes)
        {
            var corners = new[] { "minx", "miny", "maxx", "maxy" }.Select(corner => (string?)box.Attribute(corner));
            var query = version == "1.1.1" ? MapQuery.Of("compass").AsVersion111() : MapQuery.Of("compass");

            var map = await server.GetMapAsync(
                query.With(name, (string)box.Attribute(name)!).With("BBOX", string.Join(',', corners))
            );

            Compass().AssertEqualTo(map);
        }

        static IEnumerable<XElement> Children(XElement parent, string name) =>
            parent.Elements().Where(child => child.Name.LocalName == name);
    }

    private static ExpectedPicture Compass() =>
        new ExpectedPicture()
            .Fill(40, 16, 80, 56, Red)
            .Fill(160, 196, 220, 226, Red)
            .IgnoreEdges(40, 16, 80, 56)
            .IgnoreEdges(160, 196, 220, 226);

    /// <param name="box">West, south, east, north.</param>
    private static MapQuery InDegrees(string layer, string version, string crs, bool northFirst, params double[] box)
    {
        var query =
            version == "1.1.1"
                ? MapQuery.Of(layer).AsVersion111().With("SRS", crs)
                : MapQuery.Of(layer).With("CRS", crs);
        return northFirst ? query.Box(box[1], box[0], box[3], box[2]) : query.Box(box[0], box[1], box[2], box[3]);
    }
}
