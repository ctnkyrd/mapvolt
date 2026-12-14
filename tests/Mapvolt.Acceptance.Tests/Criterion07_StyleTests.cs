using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>Criterion 7: rules, conditions, scale ranges, casings, opacity and symbols (section 2 of the specification).</summary>
[Trait("Criterion", "7")]
public sealed class Criterion07_StyleTests(TestDatabase database, Criterion07_StyleTests.City city)
    : IClassFixture<Criterion07_StyleTests.City>
{
    private const string Red = "#d02010";
    private const string Green = "#20a040";
    private const string Blue = "#1040c0";
    private const string Grey = "#909090";

    private static readonly string Layers = """
          equal_text: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { label: red }, fill: "#d02010" } ] } } }
          equal_turkish: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { label: "İstanbul ığüşöç" }, fill: "#d02010" } ] } } }
          equal_quotes: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { label: "O'Brien\"; drop table x; --" }, fill: "#d02010" } ] } } }
          equal_empty: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { label: "" }, fill: "#d02010" } ] } } }
          equal_number: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { amount: 10 }, fill: "#d02010" } ] } } }
          equal_double: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { ratio: 2.5 }, fill: "#d02010" } ] } } }
          equal_whole_double: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { ratio: 1000 }, fill: "#d02010" } ] } } }
          equal_flag: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { flag: true }, fill: "#d02010" } ] } } }
          list_text: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { label: [green, lime] }, fill: "#d02010" } ] } } }
          list_number: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { amount: [5, 25] }, fill: "#d02010" } ] } } }
          is_null: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { label: null }, fill: "#d02010" } ] } } }
          range_gte_lt: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { amount: { gte: 10, lt: 20 } }, fill: "#d02010" } ] } } }
          range_gt_lte: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { amount: { gt: 10, lte: 20 } }, fill: "#d02010" } ] } } }
          below_zero: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { ratio: { lt: 0 } }, fill: "#d02010" } ] } } }
          eq_operator: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { label: { eq: blue } }, fill: "#d02010" } ] } } }
          not_equal: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { label: { ne: red } }, fill: "#d02010" } ] } } }
          two_columns: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { flag: true, amount: { gte: 5 } }, fill: "#d02010" } ] } } }
          filtered: { source: city, table: mapvolt_acceptance.swatches, filter: { flag: true, amount: { gte: 5 } }, styles: { default: { rules: [
            { fill: "#d02010" } ] } } }
          first_wins: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [
            { when: { amount: 10 }, fill: "#d02010" },
            { when: { label: [green, lime] }, fill: "#20a040" },
            { when: { flag: true }, fill: "#1040c0" },
            { fill: "#909090" } ] } } }
          outline_only: { source: city, table: mapvolt_acceptance.compass, styles: { default: { rules: [
            { when: { id: 1 }, stroke: { color: "#1040c0", width: 2 } },
            { fill: "#d02010" } ] } } }
          rule_order: { source: city, table: mapvolt_acceptance.stack, styles: { default: { rules: [
            { when: { class: top }, fill: "#d02010" },
            { when: { class: bottom }, fill: "#20a040" },
            { fill: "#1040c0" } ] } } }
          key_order: { source: city, table: mapvolt_acceptance.stack, styles: { default: { rules: [
            { fill: "#f0c040", stroke: { color: "#1040c0", width: 2 } } ] } } }
          scales: { source: city, table: mapvolt_acceptance.compass, filter: { id: 1 }, styles: { default: { rules: [
            { scale: { to: 10000 }, fill: "#d02010" },
            { scale: { from: 10000, to: 40000 }, fill: "#1040c0" } ] } } }
          casings: { source: city, table: mapvolt_acceptance.crossing, styles: { default: { rules: [
            { when: { class: major }, stroke: { color: "#f0a050", width: 6, casing: { color: "#804010", width: 2 } } },
            { stroke: { color: "#f8e080", width: 4, casing: { color: "#202020", width: 2 } } } ] } } }
          dashes: { source: city, table: mapvolt_acceptance.crossing, filter: { id: 2 }, styles: { default: { rules: [
            { stroke: { color: "#d02010", width: 2, dash: [8, 8] } } ] } } }
          border: { source: city, table: mapvolt_acceptance.border_line, styles: { default: { rules: [
            { stroke: { color: "#d02010", width: 6 } } ] } } }
          half: { source: city, table: mapvolt_acceptance.stack, styles: { default: { opacity: 0.5, rules: [
            { fill: "#d02010" } ] } } }
          glass: { source: city, table: mapvolt_acceptance.stack, styles: { default: { rules: [
            { fill: "#d0201080" } ] } } }
          square: { source: city, table: mapvolt_acceptance.places, styles: { default: { rules: [
            { symbol: { shape: square, size: 20, fill: "#d02010" } } ] } } }
          circle: { source: city, table: mapvolt_acceptance.places, styles: { default: { rules: [
            { symbol: { shape: circle, size: 20, fill: "#d02010" } } ] } } }
          diamond: { source: city, table: mapvolt_acceptance.places, styles: { default: { rules: [
            { symbol: { shape: diamond, size: 20, fill: "#d02010" } } ] } } }
          triangle: { source: city, table: mapvolt_acceptance.places, styles: { default: { rules: [
            { symbol: { shape: triangle, size: 24, fill: "#d02010" } } ] } } }
          cross: { source: city, table: mapvolt_acceptance.places, styles: { default: { rules: [
            { symbol: { shape: cross, size: 24, fill: "#d02010" } } ] } } }
          outlined_square: { source: city, table: mapvolt_acceptance.places, styles: { default: { rules: [
            { symbol: { shape: square, size: 20, fill: "#d02010", stroke: { color: "#1040c0", width: 4 } } } ] } } }
          outlined_cross: { source: city, table: mapvolt_acceptance.places, styles: { default: { rules: [
            { symbol: { shape: cross, size: 24, fill: "#d02010", stroke: { color: "#1040c0", width: 2 } } } ] } } }
          no_styles: { source: city, table: mapvolt_acceptance.compass }
        """;

    public sealed class City() : SharedServer(Documents.WithLayers(Layers));

    /// <summary>
    /// The numbers are the ids of the rows in seed.sql for which the condition is true:
    /// label red, green, lime, NULL, blue, İstanbul.., O'Brien.., Red, ''; amount 5, 10, 15, 20, NULL, 25, 30, 10, -5;
    /// ratio 0.5, 1.5, 2.5, NULL, 2.5, -1, 1000, 0.5, 0; flag t, f, t, NULL, f, t, f, NULL, t.
    /// </summary>
    [Theory]
    [InlineData("equal_text", 0)] // not 7, "Red"
    [InlineData("equal_turkish", 5)]
    [InlineData("equal_quotes", 6)]
    [InlineData("equal_empty", 8)] // not 3, NULL
    [InlineData("equal_number", 1, 7)]
    [InlineData("equal_double", 2, 4)]
    [InlineData("equal_whole_double", 6)]
    [InlineData("equal_flag", 0, 2, 5, 8)]
    [InlineData("list_text", 1, 2)]
    [InlineData("list_number", 0, 5)]
    [InlineData("is_null", 3)]
    [InlineData("range_gte_lt", 1, 2, 7)]
    [InlineData("range_gt_lte", 2, 3)]
    [InlineData("below_zero", 5)]
    [InlineData("eq_operator", 4)]
    [InlineData("not_equal", 1, 2, 4, 5, 6, 7, 8)] // a comparison with NULL is false
    [InlineData("two_columns", 0, 2, 5)]
    [InlineData("filtered", 0, 2, 5)]
    public async Task A_condition_chooses_the_rows_for_which_it_is_true(string layer, params int[] rows)
    {
        var expected = new ExpectedPicture();
        foreach (var row in rows)
        {
            Swatch(expected, row, Red);
        }

        expected.AssertEqualTo(await DrawAsync(layer));
    }

    /// <summary>1 and 7 have the amount 10, 2 is lime, 0, 5 and 8 have the flag. Row 1 is green too, but later.</summary>
    [Fact]
    public async Task The_first_matching_rule_wins()
    {
        var expected = new ExpectedPicture();
        string[] colours = [Blue, Red, Green, Grey, Grey, Blue, Grey, Red, Blue];
        for (var row = 0; row < colours.Length; row++)
        {
            Swatch(expected, row, colours[row]);
        }

        expected.AssertEqualTo(await DrawAsync("first_wins"));
    }

    /// <summary>The first square matches both rules. Were it drawn by both, it would be filled.</summary>
    [Fact]
    public async Task A_feature_is_drawn_by_one_rule_and_no_other()
    {
        var expected = new ExpectedPicture().Fill(39, 15, 81, 57, Blue).Fill(41, 17, 79, 55, "#ffffff");
        IgnoreCorners(expected, 40, 16, 80, 56).Fill(160, 196, 220, 226, Red);

        expected.AssertEqualTo(await DrawAsync("outline_only"));
    }

    /// <summary>The rows are stored as 3, 2, 1. By key the last rule would lie on top, by the rules the first one does.</summary>
    [Fact]
    public async Task The_first_rule_lies_on_top()
    {
        var expected = new ExpectedPicture()
            .Fill(100, 20, 200, 120, Blue)
            .Fill(80, 80, 180, 180, Green)
            .Fill(40, 40, 140, 140, Red);

        expected.AssertEqualTo(await DrawAsync("rule_order"));
    }

    /// <summary>Section 7: within a rule the key decides, so 1 lies below 2 and 2 below 3, outlines included.</summary>
    [Fact]
    public async Task Within_a_rule_the_larger_key_lies_on_top()
    {
        var expected = new ExpectedPicture();
        foreach (var (l, t, r, b) in new[] { (40, 40, 140, 140), (80, 80, 180, 180), (100, 20, 200, 120) })
        {
            expected.Fill(l - 1, t - 1, r + 1, b + 1, Blue).Fill(l + 1, t + 1, r - 1, b - 1, "#f0c040");
            IgnoreCorners(expected, l, t, r, b);
        }

        expected.AssertEqualTo(await DrawAsync("key_order"));
    }

    /// <summary>
    /// 336 units on 120 pixels are 1:10,000 and 1,344 units 1:40,000. These sizes are chosen because the number comes
    /// out exactly in binary too, in whatever order box width, pixels and 0.00028 are divided. One pixel more or less
    /// moves it to one side of the limit.
    /// </summary>
    [Theory]
    [InlineData(336, 121, Red)] // 1:9,917
    [InlineData(336, 120, Blue)] // 1:10,000: "to" is excluded, "from" is included
    [InlineData(336, 119, Blue)] // 1:10,084
    [InlineData(1344, 121, Blue)] // 1:39,669
    [InlineData(1344, 120, "#ffffff")] // 1:40,000
    [InlineData(1344, 119, "#ffffff")] // 1:40,336
    public async Task A_scale_range_includes_from_and_excludes_to(int side, int width, string colour)
    {
        var server = await city.GetAsync(database);

        var map = await server.GetMapAsync(
            MapQuery.Of("scales").Box(3600000, 4800000, 3600000 + side, 4800000 + side).Size(width, 120)
        );

        // The pixel in which the centre of the square 3600040 4800200 3600080 4800240 lies. It is covered completely:
        // at 11.2 units per pixel the square still reaches from column 3.6 to 7.1 and from row 98.6 to 102.1.
        var column = 60 * width / side;
        var row = (side - 220) * 120 / side;
        Assert.InRange(map[column, row].DistanceTo(Pixel.Of(colour)), 0, ExpectedPicture.Tolerance);
    }

    /// <summary>
    /// Vertical at 128 and horizontal at 180: inner line 6, casing 2 on each side. Horizontal at 100: 4 and 2, second
    /// rule. All casings lie below all inner lines, so no casing cuts the line it crosses.
    /// </summary>
    [Fact]
    public async Task All_casings_lie_below_all_inner_lines()
    {
        var expected = new ExpectedPicture()
            .Fill(0, 96, 256, 104, "#202020")
            .Fill(123, 0, 133, 256, "#804010")
            .Fill(0, 175, 256, 185, "#804010")
            .Fill(0, 98, 256, 102, "#f8e080")
            .Fill(125, 0, 131, 256, "#f0a050")
            .Fill(0, 177, 256, 183, "#f0a050");

        expected.AssertEqualTo(await DrawAsync("casings"));
    }

    /// <summary>The line starts at -100, so with 8 on and 8 off the dashes cover 12 to 20, 28 to 36 and so on.</summary>
    [Fact]
    public async Task Dashes_start_at_the_start_of_the_line_and_not_at_the_edge_of_the_picture()
    {
        var map = await DrawAsync("dashes");

        for (var column = 16; column < 250; column += 16)
        {
            Assert.InRange(map[column, 100].DistanceTo(Pixel.Of(Red)), 0, ExpectedPicture.Tolerance);
            Assert.InRange(map[column - 8, 100].DistanceTo(Pixel.Of("#ffffff")), 0, ExpectedPicture.Tolerance);
        }
    }

    /// <summary>Section 6, margins: the line runs 2 pixels below the picture and is 6 wide, so it covers row 255.</summary>
    [Fact]
    public async Task A_line_outside_the_picture_still_shows_the_half_that_reaches_in()
    {
        new ExpectedPicture().Fill(0, 255, 256, 256, Red).AssertEqualTo(await DrawAsync("border"));
    }

    /// <summary>0.5 x colour + 0.5 x white, once for the whole layer: overlaps are not darker.</summary>
    [Fact]
    public async Task Opacity_of_a_style_applies_to_the_layer_as_a_whole()
    {
        const string Mixed = "#e89088"; // (208 + 255) / 2, (32 + 255) / 2, (16 + 255) / 2
        var expected = new ExpectedPicture()
            .Fill(40, 40, 140, 140, Mixed)
            .Fill(80, 80, 180, 180, Mixed)
            .Fill(100, 20, 200, 120, Mixed);

        expected.AssertEqualTo(await DrawAsync("half"));
    }

    /// <summary>On an open background the file holds the colour itself with half alpha, as PNG asks, not a darker one.</summary>
    [Fact]
    public async Task Opacity_on_a_transparent_background_keeps_the_colour()
    {
        var server = await city.GetAsync(database);
        const string Half = "#d0201080";
        var expected = new ExpectedPicture("#00000000")
            .Fill(40, 40, 140, 140, Half)
            .Fill(80, 80, 180, 180, Half)
            .Fill(100, 20, 200, 120, Half);

        expected.AssertEqualTo(await server.GetMapAsync(MapQuery.Of("half").With("TRANSPARENT", "TRUE")));
    }

    /// <summary>Alpha 0x80 is 128 / 255. Every feature is laid over what is there, so overlaps are darker.</summary>
    [Fact]
    public async Task A_colour_with_alpha_paints_every_feature_by_itself()
    {
        var expected = new ExpectedPicture()
            .Blend(40, 40, 140, 140, Red, 128 / 255.0)
            .Blend(80, 80, 180, 180, Red, 128 / 255.0)
            .Blend(100, 20, 200, 120, Red, 128 / 255.0);

        expected.AssertEqualTo(await DrawAsync("glass"));
    }

    /// <summary>Points at 64 64 and at -4 128, 4 pixels outside: half of a symbol of 20 is 10, so 6 columns show.</summary>
    [Fact]
    public async Task A_square_symbol_covers_its_size_round_the_point_also_from_outside()
    {
        new ExpectedPicture()
            .Fill(54, 54, 74, 74, Red)
            .Fill(0, 118, 6, 138, Red)
            .AssertEqualTo(await DrawAsync("square"));
    }

    [Fact]
    public async Task A_circle_has_its_size_as_diameter()
    {
        AssertSymbol(
            await DrawAsync("circle"),
            (x, y) => Math.Sqrt(x * x + y * y) - 10,
            area: Math.PI * 100,
            tolerance: 0.04
        );
    }

    [Fact]
    public async Task A_diamond_touches_its_box_in_the_middle_of_the_sides()
    {
        AssertSymbol(await DrawAsync("diamond"), (x, y) => (Math.Abs(x) + Math.Abs(y) - 10) / Math.Sqrt(2), area: 200);
    }

    /// <summary>
    /// Section 2.1: the triangle fills a square with the side "size" and points up. With 24 its tip lies 12 above the
    /// point, its base 12 below and is 24 wide, so its sides move out by half a pixel in each row. Area 24 x 24 / 2.
    /// </summary>
    [Fact]
    public async Task A_triangle_points_up_and_fills_its_square()
    {
        AssertSymbol(
            await DrawAsync("triangle"),
            (x, y) => Math.Max(y - 12, (Math.Abs(x) - (y + 12) / 2) / Math.Sqrt(1.25)),
            area: 288
        );
    }

    /// <summary>
    /// The arms are a quarter of "size" wide: 6 of 24. So the cross lies on whole pixels: 52 to 76 in one direction and
    /// 61 to 67 in the other. Of the point at column -4 the arm to the right shows, up to column 8.
    /// </summary>
    [Fact]
    public async Task A_cross_has_arms_of_a_quarter_of_its_size()
    {
        new ExpectedPicture()
            .Fill(52, 61, 76, 67, Red)
            .Fill(61, 52, 67, 76, Red)
            .Fill(0, 125, 8, 131, Red)
            .AssertEqualTo(await DrawAsync("cross"));
    }

    /// <summary>"The stroke lies half outside": 4 wide, so 2 outside and 2 inside of the edge at 54 and 74.</summary>
    [Fact]
    public async Task The_stroke_of_a_symbol_lies_half_outside()
    {
        var square = new ExpectedPicture()
            .Fill(52, 52, 76, 76, Blue)
            .Fill(56, 56, 72, 72, Red)
            .Fill(0, 116, 8, 140, Blue)
            .Fill(0, 120, 4, 136, Red)
            .Ignore(52, 52, 54, 54) // how the outside of a corner is joined
            .Ignore(74, 52, 76, 54)
            .Ignore(52, 74, 54, 76)
            .Ignore(74, 74, 76, 76)
            .Ignore(6, 116, 8, 118)
            .Ignore(6, 138, 8, 140);

        square.AssertEqualTo(await DrawAsync("outlined_square"));
    }

    /// <summary>The stroke runs round the cross as one shape. Two bars with strokes of their own would cut its middle.</summary>
    [Fact]
    public async Task The_stroke_of_a_cross_does_not_cut_its_middle()
    {
        var map = await DrawAsync("outlined_cross");

        for (var i = 54; i < 74; i++)
        {
            for (var j = 62; j < 66; j++)
            {
                Assert.InRange(map[i, j].DistanceTo(Pixel.Of(Red)), 0, ExpectedPicture.Tolerance);
                Assert.InRange(map[j, i].DistanceTo(Pixel.Of(Red)), 0, ExpectedPicture.Tolerance);
            }
        }
        Assert.InRange(map[56, 60].DistanceTo(Pixel.Of(Blue)), 0, ExpectedPicture.Tolerance); // outside of an arm
        Assert.InRange(map[56, 61].DistanceTo(Pixel.Of(Blue)), 0, ExpectedPicture.Tolerance); // inside of an arm
    }

    /// <summary>Section 2.1: one light fill with an outline, and the colour does not change with a restart.</summary>
    [Fact]
    public async Task A_layer_without_styles_gets_a_colour_that_survives_a_restart()
    {
        var first = await (await city.GetAsync(database)).GetMapFileAsync(MapQuery.Of("no_styles"));
        await using var restarted = await TestServer.StartAsync(Documents.WithLayers(Layers));
        var second = await restarted.GetMapFileAsync(MapQuery.Of("no_styles"));

        Assert.Equal(first, second);
        var map = Png.Decode(first);
        Assert.NotEqual(Pixel.Of("#ffffff"), map[60, 36]);
        Assert.Equal(map[60, 36], map[190, 210]);
        Assert.NotEqual(map[60, 36], map[40, 36]); // the outline, 1 px round column 40
        Assert.Equal(Pixel.Of("#ffffff"), map[120, 120]);
    }

    private async Task<Png> DrawAsync(string layer) =>
        await (await city.GetAsync(database)).GetMapAsync(MapQuery.Of(layer));

    /// <summary>Square n of the table swatches, 16 x 16 pixels on a grid of 32.</summary>
    private static void Swatch(ExpectedPicture picture, int n, string colour)
    {
        var (left, top) = (8 + 32 * (n % 8), 8 + 32 * (n / 8));
        picture.Fill(left, top, left + 16, top + 16, colour);
    }

    /// <summary>How thin outlines meet at a corner ("simple") is not fixed.</summary>
    private static ExpectedPicture IgnoreCorners(ExpectedPicture picture, int l, int t, int r, int b) =>
        picture
            .Ignore(l - 1, t - 1, l + 1, t + 1)
            .Ignore(r - 1, t - 1, r + 1, t + 1)
            .Ignore(l - 1, b - 1, l + 1, b + 1)
            .Ignore(r - 1, b - 1, r + 1, b + 1);

    /// <summary>
    /// Checks the pixels round the point 64 64 by their distance from the edge. A pixel that the edge may touch is free,
    /// but all pixels together must cover the area of the shape, so the edge cannot move either. A circle gets 4%
    /// instead of 2: Skia draws one of this size 3% too small, which is 0.15 pixels of its radius.
    /// </summary>
    private static void AssertSymbol(
        Png map,
        Func<double, double, double> distanceFromEdge,
        double area,
        double tolerance = 0.02
    )
    {
        var covered = 0.0;
        for (var row = 40; row < 90; row++)
        {
            for (var column = 40; column < 90; column++)
            {
                covered += (255 - map[column, row].G) / (255.0 - Pixel.Of(Red).G);
                var distance = distanceFromEdge(column + 0.5 - 64, row + 0.5 - 64);
                if (Math.Abs(distance) < 1)
                {
                    continue;
                }
                var expected = Pixel.Of(distance < 0 ? Red : "#ffffff");
                Assert.True(
                    expected.DistanceTo(map[column, row]) <= ExpectedPicture.Tolerance,
                    $"Column {column}, row {row}: expected {expected}, got {map[column, row]}."
                );
            }
        }
        Assert.InRange(covered, area * (1 - tolerance), area * (1 + tolerance));
    }
}
