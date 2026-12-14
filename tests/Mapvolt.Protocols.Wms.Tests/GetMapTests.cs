using Mapvolt.Core;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>From the query string to the request of the Engine, and the answer with its headers.</summary>
public sealed class GetMapTests
{
    private static MapRequest Read(string query, params string[] offered)
    {
        var parameters = WmsParameters.Read(query);
        parameters.Check();
        var snapshot = Samples.Snapshot();
        if (offered.Length > 0)
        {
            var projection = new FakeProjection();
            snapshot = Samples.WithCrs(snapshot, [.. offered.Select(projection.Resolve)]);
        }

        return new GetMapReader().Read(parameters, snapshot, 4096);
    }

    [Fact]
    public async Task A_map_is_sent_with_length_type_stages_path_and_revision()
    {
        await using var server = TestServer.Start();

        using var response = await server.GetAsync(Samples.Map130);

        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(
            FakeRenderer.Png,
            await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal("image/png", response.Content.Headers.ContentType?.ToString());
        Assert.Equal(FakeRenderer.Png.Length, response.Content.Headers.ContentLength);
        Assert.Equal("live", response.Headers.GetValues("Mapvolt-Path").Single());
        Assert.Equal("17", response.Headers.GetValues("Mapvolt-Revision").Single());
        Assert.Matches(
            @"^parse;dur=[0-9.]+, fetch;dur=2\.5, draw;dur=1234\.568, rows;desc=""7""$",
            response.Headers.GetValues("Server-Timing").Single()
        );
        Assert.Equal(1, server.Renderer.DisposedMaps);
    }

    [Fact]
    public async Task Head_gives_the_headers_of_get_and_no_body()
    {
        await using var server = TestServer.Start();
        foreach (var query in new[] { Samples.Map130, "REQUEST=GetCapabilities", "REQUEST=GetMap" })
        {
            using var get = await server.GetAsync(query);
            using var message = new HttpRequestMessage(HttpMethod.Head, $"/wms?{query}");
            using var head = await server.Client.SendAsync(message, TestContext.Current.CancellationToken);

            Assert.Equal(get.StatusCode, head.StatusCode);
            Assert.Equal(get.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
            Assert.Equal(get.Content.Headers.ContentType, head.Content.Headers.ContentType);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        }
    }

    [Theory]
    [InlineData(Samples.Map130)]
    [InlineData(Samples.Map111)]
    public void Both_versions_read_the_same_map(string query)
    {
        var map = Read(query);

        var layer = Assert.Single(map.Layers);
        Assert.Equal("parcels", layer.Layer.Definition.Name);
        Assert.Equal("default", layer.Style.Name);
        Assert.Equal("EPSG:3857", map.View.Crs.Id);
        Assert.Equal(new Box(3200000, 4800000, 3201000, 4800500), map.View.Box);
        Assert.Equal(new PixelSize(400, 200), map.View.Size);
        Assert.False(map.Transparent);
        Assert.Equal(new Rgba(255, 255, 255, 255), map.Background);
    }

    // ---- axis order: the box is 1,000 m wide to the east and 500 m high to the north ----

    [Fact]
    public void Version_1_3_0_reads_a_north_first_crs_north_first()
    {
        // TUREF / TM30: OGC 06-042, 6.7.4 takes the order of the CRS; EPSG defines northing, easting.
        var map = Read(
            "VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&CRS=EPSG:5254&BBOX=4424000,743000,4424500,744000"
                + "&WIDTH=400&HEIGHT=200&FORMAT=image/png",
            "EPSG:5254"
        );

        Assert.Equal(new Box(743000, 4424000, 744000, 4424500), map.View.Box);
        Assert.Equal(1000 / (400 * 0.00028), map.ScaleDenominator, 1e-6);
    }

    [Fact]
    public void Version_1_1_1_reads_every_crs_east_first()
    {
        var map = Read(
            "VERSION=1.1.1&REQUEST=GetMap&LAYERS=parcels&SRS=EPSG:5254&BBOX=743000,4424000,744000,4424500"
                + "&WIDTH=400&HEIGHT=200&FORMAT=image/png",
            "EPSG:5254"
        );

        Assert.Equal(new Box(743000, 4424000, 744000, 4424500), map.View.Box);
        Assert.Equal(1000 / (400 * 0.00028), map.ScaleDenominator, 1e-6);
    }

    [Fact]
    public void Writing_an_axis_order_is_the_reverse_of_reading_it()
    {
        var box = new Box(1, 2, 30, 400);
        foreach (var version in Enum.GetValues<WmsVersion>())
        {
            foreach (var crs in new[] { FakeProjection.Mercator, FakeProjection.Wgs84, FakeProjection.Tm30 })
            {
                Assert.Equal(box, AxisOrder.Read(AxisOrder.Write(box, crs, version), crs, version));
            }
        }
        Assert.Equal(new AxisBox(2, 1, 400, 30), AxisOrder.Write(box, FakeProjection.Tm30, WmsVersion.V130));
        Assert.Equal(new AxisBox(1, 2, 30, 400), AxisOrder.Write(box, FakeProjection.Tm30, WmsVersion.V111));
    }

    // ---- scale ----

    [Fact]
    public void The_scale_matches_the_examples_of_the_standards()
    {
        // OGC 06-042, 7.2.4.6.9: 2 degrees are 222638.9816 m, on 600 pixels of 0.28 mm. The standard prints
        // 1325226.19 as the result, but its own numbers give 1325232.03: it divided 222638 m.
        Assert.Equal(
            222638.9816 / 600 / 0.00028,
            MapScale.Denominator(FakeProjection.Wgs84, new Box(0, 0, 2, 2), 600),
            0.001
        );
        // OGC 07-057r7, table E.4 (GoogleMapsCompatible), level 0: 559082264.0287178.
        const double Edge = 20037508.3427892;
        Assert.Equal(
            559082264.0287178,
            MapScale.Denominator(FakeProjection.Mercator, new Box(-Edge, -Edge, Edge, Edge), 256),
            1e-4
        );
    }

    [Fact]
    public void The_scale_uses_the_unit_of_the_crs()
    {
        var feet = FakeProjection.Mercator with { Id = "EPSG:2263", MetresPerUnit = 0.3048006096012192 };

        Assert.Equal(
            1000 * 0.3048006096012192 / (100 * 0.00028),
            MapScale.Denominator(feet, new Box(0, 0, 1000, 1), 100),
            1e-9
        );
    }

    [Fact]
    public void A_scale_next_to_a_whole_number_becomes_that_number()
    {
        // 50,000 x 0.00028 x 256 = 3,584 m. Far from the origin the sum loses digits.
        for (var i = 0; i < 1000; i++)
        {
            var west = 3_200_000.1 + i * 0.37;
            Assert.Equal(50_000, MapScale.Denominator(FakeProjection.Mercator, new Box(west, 0, west + 3584, 1), 256));
        }
        Assert.Equal(
            50_000.001,
            MapScale.Denominator(FakeProjection.Mercator, new Box(0, 0, 3584.0000716800, 1), 256),
            1e-7
        );
    }

    // ---- the smallest pixel: 0.01 mm ----

    private static MapRequest ReadBox(string version, string crs, string box, int width, int height) =>
        Read(
            $"VERSION={version}&LAYERS=parcels&{(version == "1.3.0" ? "CRS" : "SRS")}={crs}&BBOX={box}"
                + $"&WIDTH={width}&HEIGHT={height}&FORMAT=image/png",
            crs
        );

    // Metres: 400 px need 4 mm, 200 px need 2 mm. Degrees: 1 px needs 0.00001 m / 111,319.49 m = 8.98e-11.
    [Theory]
    [InlineData("1.3.0", "EPSG:3857", "0,0,0.004,0.002", "0,0,0.00399,1", "0,0,1,0.00199")]
    [InlineData("1.1.1", "EPSG:3857", "0,0,0.004,0.002", "0,0,0.00399,1", "0,0,1,0.00199")]
    [InlineData("1.3.0", "EPSG:5254", "0,0,0.002,0.004", "0,0,0.00199,1", "0,0,1,0.00399")]
    [InlineData("1.1.1", "EPSG:5254", "0,0,0.004,0.002", "0,0,0.00399,1", "0,0,1,0.00199")]
    [InlineData("1.3.0", "EPSG:4326", "0,0,1.7967e-8,3.5933e-8", "0,0,1.7966e-8,1", "0,0,1,3.5932e-8")]
    [InlineData("1.1.1", "EPSG:4326", "0,0,3.5933e-8,1.7967e-8", "0,0,3.5932e-8,1", "0,0,1,1.7966e-8")]
    public void A_pixel_stands_for_at_least_a_hundredth_of_a_millimetre_on_both_axes(
        string version,
        string crs,
        string smallest,
        string firstTooSmall,
        string secondTooSmall
    )
    {
        Assert.Equal(new PixelSize(400, 200), ReadBox(version, crs, smallest, 400, 200).View.Size);
        foreach (var box in new[] { firstTooSmall, secondTooSmall })
        {
            var error = Assert.Throws<MapvoltException>(() => ReadBox(version, crs, box, 400, 200));

            Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
            Assert.Contains("at least 0.01 mm", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_exact_limit_is_accepted_for_every_picture_side()
    {
        for (var side = 1; side <= 4096; side++)
        {
            var metres = (side * 0.00001m).ToString(System.Globalization.CultureInfo.InvariantCulture);

            Assert.Equal(side, ReadBox("1.3.0", "EPSG:3857", $"0,0,{metres},{metres}", side, side).View.Size.Width);
        }
    }

    [Theory]
    [InlineData("EPSG:3857", 20037508, 20037508, ".000000005")]
    [InlineData("EPSG:5254", 743000, 4424000, ".000000005")]
    [InlineData("EPSG:4326", 179, 89, ".0000000000001")]
    public void The_box_that_the_error_names_is_accepted_at_the_edge_of_the_world(
        string crs,
        int east,
        int north,
        string tiny
    )
    {
        foreach (var (width, height) in new[] { (1, 1), (256, 100), (4096, 4096) })
        {
            var error = Assert.Throws<MapvoltException>(() =>
                ReadBox("1.1.1", crs, $"{east},{north},{east}{tiny},{north + 1}", width, height)
            );
            var named = System.Text.RegularExpressions.Regex.Match(
                error.Message,
                $"at least 0(\\.[0-9]+) to the east and 0(\\.[0-9]+) to the north in units of {crs}"
            );
            Assert.True(named.Success, error.Message);

            var box = $"{east},{north},{east}{named.Groups[1].Value},{north}{named.Groups[2].Value}";
            Assert.Equal(new PixelSize(width, height), ReadBox("1.1.1", crs, box, width, height).View.Size);
        }
    }

    [Theory]
    [InlineData("1e300,1e300,1.1e300,1.1e300")] // far outside the world
    [InlineData("-1e300,-1e300,1e300,1e300")]
    [InlineData("1e15,1e15,1000000000000001,1000000000000001")]
    [InlineData("-1e302,0,1e302,0.00001")]
    public void A_box_may_have_any_size_of_number_and_the_scale_stays_a_number(string box)
    {
        var map = ReadBox("1.3.0", "EPSG:3857", box, 1, 1);

        Assert.True(double.IsFinite(map.ScaleDenominator) && map.ScaleDenominator > 0);
        Assert.True(double.IsNormal(map.View.Size.Width / (map.View.Box.MaxX - map.View.Box.MinX)));
    }

    // ---- layers and styles ----

    [Theory]
    [InlineData("", "parcels/default", "roads/default", "stops/first")] // "default", else the first
    [InlineData("&STYLES=", "parcels/default", "roads/default", "stops/first")]
    [InlineData("&STYLES=,,", "parcels/default", "roads/default", "stops/first")]
    [InlineData("&STYLES=,,,", "parcels/default", "roads/default", "stops/first")] // 06-042, 7.3.3.4
    [InlineData("&STYLES=outline,,second", "parcels/outline", "roads/default", "stops/second")]
    [InlineData("&STYLES=%2Cthin%2C", "parcels/default", "roads/thin", "stops/first")]
    public void Styles_belong_to_layers_by_position(string styles, params string[] expected)
    {
        var map = Read(
            "VERSION=1.3.0&LAYERS=parcels,roads,stops&CRS=EPSG:3857&BBOX=0,0,2,1&WIDTH=2&HEIGHT=1&FORMAT=image/png"
                + styles
        );

        Assert.Equal(expected, map.Layers.Select(l => $"{l.Layer.Definition.Name}/{l.Style.Name}"));
    }

    [Fact]
    public void The_first_layer_of_the_list_is_the_lowest()
    {
        var map = Read(Samples.Map130.Replace("LAYERS=parcels", "LAYERS=stops,parcels", StringComparison.Ordinal));

        Assert.Equal(["stops", "parcels"], map.Layers.Select(l => l.Layer.Definition.Name));
    }

    // ---- colours and other values ----

    [Theory]
    [InlineData("", false)]
    [InlineData("&TRANSPARENT=", false)]
    [InlineData("&TRANSPARENT=TRUE", true)]
    [InlineData("&TRANSPARENT=true", true)]
    [InlineData("&TRANSPARENT=1", true)]
    [InlineData("&TRANSPARENT=FALSE", false)]
    [InlineData("&TRANSPARENT=false", false)]
    [InlineData("&TRANSPARENT=0", false)]
    public void Transparent_is_read(string text, bool expected) =>
        Assert.Equal(expected, Read(Samples.Map130 + text).Transparent);

    [Fact]
    public void The_background_is_read_as_red_green_blue()
    {
        Assert.Equal(new Rgba(0x12, 0xAB, 0xEF, 255), Read(Samples.Map130 + "&BGCOLOR=0x12aBEf").Background);
    }

    [Fact]
    public void Numbers_may_have_signs_fractions_and_exponents()
    {
        var map = Read(
            "VERSION=1.3.0&LAYERS=parcels&CRS=EPSG:3857&BBOX=-1.5e3,-.5,%2B2E%2B03,7.&WIDTH=2&HEIGHT=1&FORMAT=image/png"
        );

        Assert.Equal(new Box(-1500, -0.5, 2000, 7), map.View.Box);
    }

    // ---- reading of parameters, section 13 ----

    [Theory]
    [InlineData(
        "service=wms&version=1.3.0&request=getmap&layers=parcels&crs=EPSG:3857&bbox=0,0,2,1&width=2&height=1&format=IMAGE/PNG"
    )]
    [InlineData(
        "VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&layers=parcels&CRS=EPSG:3857&BBOX=0,0,2,1&WIDTH=2&Width=2&HEIGHT=1&FORMAT=image/png&format=Image/PNG&REQUEST=GETMAP"
    )]
    [InlineData(
        "VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&CRS=EPSG:3857&SRS=EPSG:4326&BBOX=0,0,2,1&WIDTH=2&HEIGHT=1&FORMAT=image/png&DPI=96&dpi=72&MAP_RESOLUTION=x&FORMAT_OPTIONS=dpi:300&EXCEPTIONS=INIMAGE&TILED=true&foo=1&foo=2&=3&&"
    )]
    public async Task Case_repeats_and_unknown_parameters_do_no_harm(string query)
    {
        await using var server = TestServer.Start();

        using var response = await server.GetAsync(query);

        Assert.Equal("image/png", response.Content.Headers.ContentType?.ToString());
        Assert.Equal(new Box(0, 0, 2, 1), server.Renderer.Last!.View.Box);
        Assert.Equal(new PixelSize(2, 1), server.Renderer.Last.View.Size);
    }

    [Fact]
    public void Fifty_layers_are_allowed()
    {
        var map = Read(
            Samples.Map130.Replace(
                "LAYERS=parcels",
                "LAYERS=" + string.Join(',', Enumerable.Repeat("parcels", 50)),
                StringComparison.Ordinal
            )
        );

        Assert.Equal(50, map.Layers.Length);
    }
}
