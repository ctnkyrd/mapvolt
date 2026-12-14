using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>Criterion 8: the same rows give the same file, and tiles fit together.</summary>
[Trait("Criterion", "8")]
public sealed class Criterion08_OrderAndTileTests(TestDatabase database, Criterion08_OrderAndTileTests.City city)
    : IClassFixture<Criterion08_OrderAndTileTests.City>
{
    private const string Style =
        "styles: { default: { rules: [ { when: { class: a }, fill: \"#f0c040\", stroke: { color: \"#202020\", width: 1.5 } }, "
        + "{ fill: \"#80b0e080\", stroke: { color: \"#a02020\", width: 3 } } ] } }";

    private static readonly string Layers = $$"""
          integer_forward: { source: city, table: mapvolt_acceptance.order_forward, {{Style}} }
          integer_backward: { source: city, table: mapvolt_acceptance.order_backward, {{Style}} }
          text_forward: { source: city, table: mapvolt_acceptance.order_forward, key: code, {{Style}} }
          text_backward: { source: city, table: mapvolt_acceptance.order_backward, key: code, {{Style}} }
          several_forward: { source: city, table: mapvolt_acceptance.order_forward, key: [class, id], {{Style}} }
          several_backward: { source: city, table: mapvolt_acceptance.order_backward, key: [class, id], {{Style}} }
          view_forward: { source: city, table: mapvolt_acceptance.order_forward_view, {{Style}} }
          view_backward: { source: city, table: mapvolt_acceptance.order_backward_view, {{Style}} }
          parcels:
            source: city
            table: cadastre.parcels
            styles:
              default:
                opacity: 0.8
                rules:
                  - when: { status: disputed }
                    fill: "#d05040"
                    stroke: { color: "#602010", width: 1.5 }
                  - fill: "#b08060"
                    stroke: { color: "#604020", width: 1 }
          roads:
            source: city
            table: osm.roads
            filter: { tunnel: false }
            styles:
              default:
                rules:
                  - when: { class: motorway }
                    stroke: { color: "#f0a050", width: 5, casing: { color: "#804010", width: 1 } }
                  - when: { class: [primary, secondary] }
                    stroke: { color: "#f8e080", width: 3, casing: { color: "#808080", width: 1 } }
                  - when: { class: footway }
                    scale: { to: 10000 }
                    stroke: { color: "#a06060", width: 1, dash: [4, 3] }
                  - scale: { to: 50000 }
                    stroke: { color: "#ffffff", width: 2, casing: { color: "#a0a0a0", width: 1 } }
          stops:
            source: city
            table: transit.stops
            key: stop_code
            styles:
              default:
                rules:
                  - scale: { to: 25000 }
                    symbol: { shape: circle, size: 8, fill: "#2060c0", stroke: { color: "#ffffff", width: 1 } }
        """;

    public sealed class City() : SharedServer(Documents.WithLayers(Layers));

    /// <summary>
    /// The two tables hold the same 48 overlapping squares, stored in opposite order. A table without any key is not
    /// in this list: section 7 sorts it by its physical place and says so.
    /// </summary>
    [Theory]
    [InlineData("integer")]
    [InlineData("text")]
    [InlineData("several")]
    [InlineData("view")] // no key: sorted by the bytes of the shape
    public async Task Two_physical_orders_give_the_identical_file(string key)
    {
        var server = await city.GetAsync(database);

        var forward = await server.GetMapFileAsync(MapQuery.Of(key + "_forward"));
        var backward = await server.GetMapFileAsync(MapQuery.Of(key + "_backward"));

        AssertManyColours(Png.Decode(forward));
        Assert.Equal(forward, backward);
    }

    /// <summary>
    /// 1:3,571 and 1:8,929, both below 1:10,000, so every rule of the example is active and dashes are drawn. The
    /// roads are drawn on grey, because some of them are white.
    /// </summary>
    [Theory]
    [InlineData("parcels", 1.0)]
    [InlineData("roads", 1.0)]
    [InlineData("stops", 1.0)]
    [InlineData("parcels,roads,stops", 1.0)]
    [InlineData("parcels,roads,stops", 2.5)]
    public async Task A_large_map_and_its_16_tiles_differ_by_at_most_2(string layers, double unitsPerPixel)
    {
        const int Tiles = 4;
        var grid = new PixelGrid(3600000, 4801024, unitsPerPixel);
        var server = await city.GetAsync(database);
        var query = OnGrey(layers);

        var whole = await server.GetMapAsync(grid.Cut(query, 0, 0, Tiles * Side));
        var joined = await JoinTilesAsync(server, query, grid, Tiles);

        AssertManyColours(whole);
        AssertSame(whole, joined, 0, 0);
    }

    /// <summary>
    /// Section 6, "Cells". A picture of 1024 px has the same cells as its tiles, whatever the server counts them from.
    /// This one begins inside of a tile: in its middle, and once at a place that is no multiple of anything. The grid
    /// is that of web map tiles: its corner is a multiple of 256 pixels from the origin of EPSG:3857.
    /// </summary>
    [Theory]
    [InlineData("parcels", 1.0, 128, 128)]
    [InlineData("roads", 1.0, 128, 128)]
    [InlineData("stops", 1.0, 128, 128)]
    [InlineData("parcels,roads,stops", 1.0, 128, 128)]
    [InlineData("parcels,roads,stops", 2.5, 128, 128)]
    [InlineData("parcels,roads,stops", 1.0, 37, 90)]
    public async Task A_map_that_begins_inside_of_a_tile_and_its_9_tiles_differ_by_at_most_2(
        string layers,
        double unitsPerPixel,
        int left,
        int top
    )
    {
        var grid = WebMapGrid(unitsPerPixel);
        var server = await city.GetAsync(database);
        var query = OnGrey(layers);

        var map = await server.GetMapAsync(grid.Cut(query, left, top, 640));
        var joined = await JoinTilesAsync(server, query, grid, 3);

        AssertManyColours(map);
        AssertSame(map, joined, left, top);
    }

    /// <summary>A client such as QGIS asks for a little more than it shows. The part in common is the same map.</summary>
    [Theory]
    [InlineData("parcels", 1.0)]
    [InlineData("roads", 1.0)]
    [InlineData("stops", 1.0)]
    [InlineData("parcels,roads,stops", 1.0)]
    [InlineData("parcels,roads,stops", 2.5)]
    public async Task A_map_and_the_middle_of_a_larger_one_differ_by_at_most_2(string layers, double unitsPerPixel)
    {
        const int Border = (960 - 640) / 2;
        var grid = WebMapGrid(unitsPerPixel);
        var server = await city.GetAsync(database);
        var query = OnGrey(layers);

        var map = await server.GetMapAsync(grid.Cut(query, 128, 128, 640));
        var larger = await server.GetMapAsync(grid.Cut(query, 128 - Border, 128 - Border, 960));

        AssertManyColours(map);
        AssertSame(map, larger, Border, Border);
    }

    private const int Side = 256;

    private static MapQuery OnGrey(string layers) => MapQuery.Of(layers.Split(',')).With("BGCOLOR", "0xC0C0C0");

    /// <summary>A corner of a web map tile near the shapes: whole tiles from the origin of EPSG:3857.</summary>
    private static PixelGrid WebMapGrid(double unitsPerPixel)
    {
        var tile = Side * unitsPerPixel;
        return new PixelGrid(Math.Ceiling(3600000 / tile) * tile, Math.Ceiling(4801024 / tile) * tile, unitsPerPixel);
    }

    private static async Task<Png> JoinTilesAsync(TestServer server, MapQuery query, PixelGrid grid, int count)
    {
        var tiles = new Png[count][];
        for (var row = 0; row < count; row++)
        {
            tiles[row] = new Png[count];
            for (var column = 0; column < count; column++)
            {
                tiles[row][column] = await server.GetMapAsync(grid.Cut(query, column * Side, row * Side, Side));
            }
        }
        return Png.Join(tiles);
    }

    /// <summary>Compares the map with the part of the larger picture that begins at the given pixel.</summary>
    private static void AssertSame(Png map, Png larger, int left, int top)
    {
        const int Allowed = 2;
        var (worst, place, above) = (0, "", 0);
        for (var row = 0; row < map.Height; row++)
        {
            for (var column = 0; column < map.Width; column++)
            {
                var (one, other) = (map[column, row], larger[left + column, top + row]);
                var distance = one.DistanceTo(other);
                above += distance > Allowed ? 1 : 0;
                if (distance > worst)
                {
                    (worst, place) = (distance, $"column {column}, row {row}: {one} and {other}");
                }
            }
        }
        Assert.True(
            worst <= Allowed,
            $"{above} of {map.Width * map.Height} pixels differ by more than {Allowed} of 255. The largest difference is {worst}, at {place}."
        );
    }

    /// <summary>Pixels counted to the right and down from a corner.</summary>
    private sealed record PixelGrid(double West, double North, double UnitsPerPixel)
    {
        public MapQuery Cut(MapQuery query, int left, int top, int side)
        {
            var (west, north) = (West + left * UnitsPerPixel, North - top * UnitsPerPixel);
            var length = side * UnitsPerPixel;
            return query.Box(west, north - length, west + length, north).Size(side, side);
        }
    }

    /// <summary>Two empty pictures would be equal as well.</summary>
    private static void AssertManyColours(Png map)
    {
        var colours = new HashSet<Pixel>();
        for (var row = 0; row < map.Height; row++)
        {
            for (var column = 0; column < map.Width; column++)
            {
                colours.Add(map[column, row]);
            }
        }
        Assert.True(colours.Count >= 5, $"The picture has only {colours.Count} colours.");
    }
}
