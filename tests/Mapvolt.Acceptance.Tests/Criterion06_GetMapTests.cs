using System.Net;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Criterion 6: known shapes have the expected colour at the expected pixel. The two squares of the table compass
/// cover the columns 40 to 79 in the rows 16 to 55 (north-west) and 160 to 219 in 196 to 225 (south-east) of the home
/// box, see seed.sql. Every pixel of a picture is compared, so a shape in the wrong place always shows.
/// </summary>
[Trait("Criterion", "6")]
public sealed class Criterion06_GetMapTests(TestDatabase database, Criterion06_GetMapTests.City city)
    : IClassFixture<Criterion06_GetMapTests.City>
{
    private const string Red = "#d02010";
    private const string Blue = "#1040c0";
    private const string Green = "#20a040";

    private static readonly string Layers = """
          compass:
            source: city
            table: mapvolt_acceptance.compass
            styles:
              night: { rules: [ { fill: "#1040c0" } ] }
              default: { rules: [ { fill: "#d02010" } ] }
          degrees:
            source: city
            table: mapvolt_acceptance.compass_degrees
            styles:
              default: { rules: [ { fill: "#d02010" } ] }
          no_default:
            source: city
            table: mapvolt_acceptance.compass
            styles:
              first: { rules: [ { fill: "#20a040" } ] }
              second: { rules: [ { fill: "#1040c0" } ] }
          stack:
            source: city
            table: mapvolt_acceptance.stack
            styles:
              default: { rules: [ { fill: "#20a040" } ] }
          empty:
            source: city
            table: mapvolt_acceptance.nothing_here
            extent: [3600000, 4800000, 3600256, 4800256]
            styles:
              default: { rules: [ { fill: "#d02010" } ] }
          turkish:
            source: city
            table: "mapvolt_acceptance.İlçe Sınırı"
            styles:
              default: { rules: [ { when: { "Adı": "Çankaya" }, fill: "#d02010" }, { when: { "Adı": "Iğdır" }, fill: "#1040c0" } ] }
        """;

    public sealed class City() : SharedServer(Documents.WithLayers(Layers));

    private static ExpectedPicture Compass(string colour, string background = "#ffffff") =>
        new ExpectedPicture(background).Fill(40, 16, 80, 56, colour).Fill(160, 196, 220, 226, colour);

    [Fact]
    public async Task Version_1_3_0_with_CRS_draws_the_shapes_in_their_place_and_north_is_up()
    {
        var map = await DrawAsync(MapQuery.Of("compass"));

        Compass(Red).AssertEqualTo(map);
    }

    [Fact]
    public async Task Version_1_1_1_with_SRS_draws_the_same_map()
    {
        var map = await DrawAsync(MapQuery.Of("compass").AsVersion111());

        Compass(Red).AssertEqualTo(map);
    }

    /// <summary>The same squares, stored in EPSG:4326. Edges may be off by the rounding of 0.05 px.</summary>
    [Fact]
    public async Task A_table_in_degrees_lies_in_the_same_place()
    {
        var map = await DrawAsync(MapQuery.Of("degrees"));

        Compass(Red).IgnoreEdges(40, 16, 80, 56).IgnoreEdges(160, 196, 220, 226).AssertEqualTo(map);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 300)]
    [InlineData(333, 77)]
    [InlineData(1920, 1080)]
    public async Task The_picture_has_the_requested_size(int width, int height)
    {
        var map = await DrawAsync(MapQuery.Of("compass").Size(width, height));

        Assert.Equal((width, height), (map.Width, map.Height));
    }

    /// <summary>512 x 128 pixels for a square box: one pixel is half a unit wide and two units high.</summary>
    [Fact]
    public async Task A_picture_with_another_shape_than_its_box_is_stretched()
    {
        var map = await DrawAsync(MapQuery.Of("compass").Size(512, 128));

        new ExpectedPicture(width: 512, height: 128)
            .Fill(80, 8, 160, 28, Red)
            .Fill(320, 98, 440, 113, Red)
            .AssertEqualTo(map);
    }

    /// <summary>The box is the western half at double size, moved 8 units south: rows move up by 16 pixels.</summary>
    [Fact]
    public async Task Another_box_moves_and_scales_the_shapes()
    {
        var map = await DrawAsync(MapQuery.Of("compass").Box(3600000, 4800120, 3600128, 4800248));

        new ExpectedPicture().Fill(80, 16, 160, 96, Red).AssertEqualTo(map);
    }

    [Fact]
    public async Task An_empty_table_and_an_empty_place_give_an_empty_picture()
    {
        new ExpectedPicture().AssertEqualTo(await DrawAsync(MapQuery.Of("empty")));
        new ExpectedPicture().AssertEqualTo(await DrawAsync(MapQuery.Of("compass").Box(0, 0, 256, 256)));
    }

    [Fact]
    public async Task TRANSPARENT_leaves_the_background_open()
    {
        var map = await DrawAsync(MapQuery.Of("compass").With("TRANSPARENT", "TRUE"));

        Compass(Red, background: "#00000000").AssertEqualTo(map);
    }

    [Theory]
    [InlineData("0x102030", "#102030")]
    [InlineData("0xFFEEDD", "#ffeedd")]
    [InlineData("0xffeedd", "#ffeedd")]
    public async Task BGCOLOR_fills_the_background(string parameter, string colour)
    {
        var map = await DrawAsync(MapQuery.Of("compass").With("TRANSPARENT", "FALSE").With("BGCOLOR", parameter));

        Compass(Red, colour).AssertEqualTo(map);
    }

    /// <summary>The square 40 40 140 140 of the stack covers the rows 40 to 55 of the north-west square, or the reverse.</summary>
    [Fact]
    public async Task The_last_layer_lies_on_top()
    {
        var stackOnTop = await DrawAsync(MapQuery.Of("compass", "stack"));
        var compassOnTop = await DrawAsync(MapQuery.Of("stack", "compass"));

        Stack(Compass(Red)).AssertEqualTo(stackOnTop);
        Stack(new ExpectedPicture())
            .Fill(40, 16, 80, 56, Red)
            .Fill(160, 196, 220, 226, Red)
            .AssertEqualTo(compassOnTop);

        static ExpectedPicture Stack(ExpectedPicture below) =>
            below.Fill(40, 40, 140, 140, Green).Fill(80, 80, 180, 180, Green).Fill(100, 20, 200, 120, Green);
    }

    [Theory]
    [InlineData("compass", "", Red)]
    [InlineData("compass", "default", Red)]
    [InlineData("compass", "night", Blue)]
    [InlineData("no_default", "", Green)] // no style is called default: the first one
    [InlineData("no_default", "second", Blue)]
    public async Task STYLES_chooses_the_style_and_empty_means_default(string layer, string style, string colour)
    {
        var map = await DrawAsync(MapQuery.Of(layer).With("STYLES", style));

        Compass(colour).AssertEqualTo(map);
    }

    /// <summary>One empty place between commas means the default style of that layer.</summary>
    [Fact]
    public async Task STYLES_has_one_entry_for_each_layer()
    {
        var map = await DrawAsync(MapQuery.Of("stack", "compass").With("STYLES", ",night"));

        Assert.Equal(Pixel.Of(Blue), map[60, 30]);
        Assert.Equal(Pixel.Of(Green), map[130, 130]);
    }

    /// <summary>Çankaya covers columns 40 to 79, Iğdır 120 to 159, both the rows 40 to 79.</summary>
    [Fact]
    public async Task Names_with_spaces_and_Turkish_letters_are_found()
    {
        var map = await DrawAsync(MapQuery.Of("turkish"));

        new ExpectedPicture().Fill(40, 40, 80, 80, Red).Fill(120, 40, 160, 80, Blue).AssertEqualTo(map);
    }

    /// <summary>Section 13: what clients add or write differently without changing the map.</summary>
    [Fact]
    public async Task Parameters_are_read_as_clients_send_them()
    {
        var plain = MapQuery.Of("compass");
        MapQuery[] forms =
        [
            plain.NamesInLowerCase(),
            plain.With("SERVICE", "wms").With("REQUEST", "getmap").With("FORMAT", "IMAGE/PNG"),
            plain.Without("SERVICE"),
            plain.Add("WIDTH", "256"), // the same value twice counts once
            plain.Add("_olSalt", "0.123").Add("TILED", "true"),
            plain.Add("DPI", "300").Add("MAP_RESOLUTION", "300").Add("FORMAT_OPTIONS", "dpi:300"), // QGIS
        ];

        foreach (var form in forms)
        {
            Compass(Red).AssertEqualTo(await DrawAsync(form));
        }
    }

    [Fact]
    public async Task The_answer_names_its_type_and_length()
    {
        var server = await city.GetAsync(database);

        using var answer = await server.Client.GetAsync(
            MapQuery.Of("compass").ToString(),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("image/png", answer.Content.Headers.ContentType?.ToString());
        var body = await answer.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(body.Length, answer.Content.Headers.ContentLength);
    }

    private async Task<Png> DrawAsync(MapQuery query) => await (await city.GetAsync(database)).GetMapAsync(query);
}
