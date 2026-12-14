using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// Requests as the clients build them with default settings. The order of the parameters, their case and the
/// encoding were read in the sources named at each test; the numbers were made with the arithmetic found there.
/// </summary>
public sealed class ClientRequestTests
{
    private static async Task<TestServer> SendAsync(string query)
    {
        var server = TestServer.Start();
        using var response = await server.GetAsync(query);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.Content.Headers.ContentType?.ToString() == "image/png", body);
        return server;
    }

    // QGIS 3.40.0, QgsWmsProvider::createRequestUrlWMS, setQueryItem and formatDouble:
    // https://github.com/qgis/QGIS/blob/final-3_40_0/src/providers/wms/qgswmsprovider.cpp#L1267
    // The version comes from our Capabilities. Numbers have up to 19 significant digits.
    [Fact]
    public async Task Qgis_asks_for_a_map()
    {
        await using var server = await SendAsync(
            "SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap"
                + "&BBOX=3207069.01451444719%2C4972802.124635835178%2C3252931.231485553086%2C5007198.787364165299"
                + "&CRS=EPSG%3A3857&WIDTH=1200&HEIGHT=900&LAYERS=parcels%2Croads&STYLES=default%2Cthin"
                + "&FORMAT=image%2Fpng&DPI=96&MAP_RESOLUTION=96&FORMAT_OPTIONS=dpi%3A96&TRANSPARENT=TRUE"
        );

        var map = server.Renderer.Last!;
        Assert.Equal(new Box(3207069.014514447, 4972802.124635835, 3252931.231485553, 5007198.787364165), map.View.Box);
        Assert.Equal(new PixelSize(1200, 900), map.View.Size);
        Assert.Equal(["default", "thin"], map.Layers.Select(layer => layer.Style.Name));
        Assert.True(map.Transparent);
    }

    // OpenLayers 10.2.1, ol/source/wms.js getRequestParams, getImageSrc, getRequestUrl and ol/uri.js appendParams:
    // https://github.com/openlayers/openlayers/blob/v10.2.1/src/ol/source/wms.js
    // TileWMS, tile 10/594/384 of the default grid with 256 pixels.
    [Fact]
    public async Task OpenLayers_asks_for_a_tile()
    {
        await using var server = await SendAsync(
            "REQUEST=GetMap&SERVICE=WMS&VERSION=1.3.0&FORMAT=image%2Fpng&STYLES=&TRANSPARENT=true&LAYERS=parcels"
                + "&WIDTH=256&HEIGHT=256&CRS=EPSG%3A3857"
                + "&BBOX=3209132.1955248415%2C4970241.327215301%2C3248267.9540068517%2C5009377.085697311"
        );

        var map = server.Renderer.Last!;
        Assert.Equal(
            new Box(3209132.1955248415, 4970241.327215301, 3248267.9540068517, 5009377.085697311),
            map.View.Box
        );
        // Level 10 of the web map grid: 559082264.0287178 / 1024 (OGC 07-057r7, table E.4).
        Assert.Equal(559082264.0287178 / 1024, map.ScaleDenominator, 1e-4);
        Assert.True(map.Transparent);
    }

    // The same sources with ImageWMS: ratio 1.5 around a view of 800 x 600 pixels.
    [Fact]
    public async Task OpenLayers_asks_for_one_large_picture()
    {
        await using var server = await SendAsync(
            "REQUEST=GetMap&SERVICE=WMS&VERSION=1.3.0&FORMAT=image%2Fpng&STYLES=&TRANSPARENT=true"
                + "&LAYERS=parcels%2Croads&WIDTH=1200&HEIGHT=900&CRS=EPSG%3A3857"
                + "&BBOX=3207069.014514447%2C4972802.124635835%2C3252931.231485553%2C5007198.787364165"
        );

        Assert.Equal(new PixelSize(1200, 900), server.Renderer.Last!.View.Size);
    }

    private const string LeafletTile =
        "service=WMS&request=GetMap&layers=parcels&styles=&format={0}&transparent={1}&version=1.1.1"
        + "&width=256&height=256&srs=EPSG%3A3857"
        + "&bbox=3209132.19552484,4970241.327215301,3248267.9540068503,5009377.085697314";

    // Leaflet 1.9.4, src/layer/tile/TileLayer.WMS.js getTileUrl and src/core/Util.js getParamString:
    // https://github.com/Leaflet/Leaflet/blob/v1.9.4/src/layer/tile/TileLayer.WMS.js
    // Version 1.1.1 with srs, names in lower case, bbox not encoded. With the format and transparent options that
    // its manual advises for layers on top of others.
    [Fact]
    public async Task Leaflet_asks_for_a_tile()
    {
        await using var server = await SendAsync(string.Format(null, LeafletTile, "image%2Fpng", "true"));

        var map = server.Renderer.Last!;
        Assert.Equal(new Box(3209132.19552484, 4970241.327215301, 3248267.9540068503, 5009377.085697314), map.View.Box);
        Assert.True(map.Transparent);
    }

    // The default format of Leaflet is JPEG, which Mapvolt does not offer. The text names the cure.
    [Fact]
    public async Task Leaflet_without_options_is_told_to_ask_for_png()
    {
        await using var server = TestServer.Start();

        var (code, text) = await server.GetErrorAsync(string.Format(null, LeafletTile, "image%2Fjpeg", "false"));

        Assert.Equal("InvalidFormat", code);
        Assert.Contains("Use FORMAT=image/png", text, StringComparison.Ordinal);
    }
}
