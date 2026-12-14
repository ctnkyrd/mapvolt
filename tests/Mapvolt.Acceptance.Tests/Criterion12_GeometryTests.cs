using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Criterion 12, the part that is visible in a picture: one test for each case of section 4. Every group of rows of
/// the table geometry_cases is its own layer. The decoder itself is tested next to its code.
/// </summary>
[Trait("Criterion", "12")]
public sealed class Criterion12_GeometryTests(TestDatabase database, Criterion12_GeometryTests.City city)
    : IClassFixture<Criterion12_GeometryTests.City>
{
    private const string Red = "#d02010";
    private const string Blue = "#1040c0";
    private const string Green = "#20a040";
    private const string White = "#ffffff";

    private const string Fill = "styles: { default: { rules: [ { fill: \"#d02010\" } ] } }";
    private const string Line = "styles: { default: { rules: [ { stroke: { color: \"#1040c0\", width: 4 } } ] } }";
    private const string Symbol =
        "styles: { default: { rules: [ { symbol: { shape: square, size: 20, fill: \"#20a040\" } } ] } }";
    private const string All =
        "styles: { default: { rules: [ { fill: \"#d02010\", stroke: { color: \"#1040c0\", width: 2 }, "
        + "symbol: { shape: square, size: 20, fill: \"#20a040\" } } ] } }";
    private const string Cases = "source: city, table: mapvolt_acceptance.geometry_cases";

    private static readonly string Layers = $$"""
          nothing: { {{Cases}}, filter: { grp: nothing }, {{All}} }
          multipolygon: { {{Cases}}, filter: { grp: multipolygon }, {{Fill}} }
          multiline: { {{Cases}}, filter: { grp: multiline }, {{Line}} }
          multipoint: { {{Cases}}, filter: { grp: multipoint }, {{Symbol}} }
          collection: { {{Cases}}, filter: { grp: collection }, {{All}} }
          holes: { {{Cases}}, filter: { grp: holes }, {{Fill}} }
          twice: { {{Cases}}, filter: { grp: twice }, {{Fill}} }
          curve: { {{Cases}}, filter: { grp: curve }, {{Fill}} }
          multisurface: { {{Cases}}, filter: { grp: multisurface }, {{Fill}} }
          arc: { {{Cases}}, filter: { grp: arc }, {{Line}} }
          far: { {{Cases}}, filter: { grp: far }, {{Fill}} }
          not_finite: { {{Cases}}, filter: { grp: not finite }, {{All}} }
          surfaces: { {{Cases}}, filter: { grp: surfaces }, {{Fill}} }
          everything: { {{Cases}}, {{All}} }
          declared_curve: { source: city, table: mapvolt_acceptance.curves, {{Fill}} }
          with_z: { source: city, table: mapvolt_acceptance.dimensions, geometry: z, {{Fill}} }
          with_m: { source: city, table: mapvolt_acceptance.dimensions, geometry: m, {{Fill}} }
          with_zm: { source: city, table: mapvolt_acceptance.dimensions, geometry: zm, {{Fill}} }
          named_srid: { source: city, table: mapvolt_acceptance.without_srid, srid: 3857, {{Fill}} }
        """;

    public sealed class City() : SharedServer(Documents.WithLayers(Layers));

    /// <summary>What remains in the groups with an odd row: the rectangle 40 40 80 80 next to it.</summary>
    private static ExpectedPicture Witness => new ExpectedPicture().Fill(40, 40, 80, 80, Red);

    [Fact]
    public async Task NULL_and_empty_shapes_are_not_drawn_and_do_no_harm()
    {
        var expected = new ExpectedPicture().Fill(39, 39, 81, 81, Blue).Fill(41, 41, 79, 79, Red);

        IgnoreCorners(expected, 40, 40, 80, 80).AssertEqualTo(await DrawAsync("nothing"));
    }

    [Fact]
    public async Task A_multipolygon_is_drawn_with_all_parts()
    {
        new ExpectedPicture()
            .Fill(20, 20, 60, 60, Red)
            .Fill(100, 120, 180, 200, Red)
            .AssertEqualTo(await DrawAsync("multipolygon"));
    }

    [Fact]
    public async Task A_multilinestring_is_drawn_with_all_parts()
    {
        new ExpectedPicture()
            .Fill(0, 38, 256, 42, Blue)
            .Fill(0, 198, 256, 202, Blue)
            .AssertEqualTo(await DrawAsync("multiline"));
    }

    [Fact]
    public async Task A_multipoint_has_a_symbol_at_every_point()
    {
        new ExpectedPicture()
            .Fill(54, 54, 74, 74, Green)
            .Fill(182, 182, 202, 202, Green)
            .AssertEqualTo(await DrawAsync("multipoint"));
    }

    /// <summary>"Each part as its kind, with the parts of the rule that fit it": the line has no fill, the point no stroke.</summary>
    [Fact]
    public async Task A_collection_draws_each_part_as_its_kind()
    {
        var expected = new ExpectedPicture()
            .Fill(19, 19, 61, 61, Blue)
            .Fill(21, 21, 59, 59, Red)
            .Fill(0, 127, 256, 129, Blue)
            .Fill(182, 182, 202, 202, Green);

        IgnoreCorners(expected, 20, 20, 60, 60).AssertEqualTo(await DrawAsync("collection"));
    }

    [Theory]
    [InlineData("with_z", 20)]
    [InlineData("with_m", 100)]
    [InlineData("with_zm", 180)]
    public async Task Z_and_M_are_dropped(string layer, int left)
    {
        new ExpectedPicture().Fill(left, 20, left + 40, 60, Red).AssertEqualTo(await DrawAsync(layer));
    }

    /// <summary>Four squares with a hole, for every pair of ring directions: the stored direction does not matter.</summary>
    [Fact]
    public async Task A_hole_stays_open_whatever_the_direction_of_the_rings()
    {
        var expected = new ExpectedPicture();
        foreach (var (left, top) in new[] { (20, 20), (140, 20), (20, 140), (140, 140) })
        {
            expected.Fill(left, top, left + 80, top + 80, Red).Fill(left + 20, top + 20, left + 60, top + 60, White);
        }

        expected.AssertEqualTo(await DrawAsync("holes"));
    }

    [Fact]
    public async Task A_ring_that_goes_round_twice_is_filled()
    {
        new ExpectedPicture().Fill(40, 40, 100, 100, Red).AssertEqualTo(await DrawAsync("twice"));
    }

    /// <summary>A circle of radius 40 round 128 128. Its four stored points alone would give a diamond.</summary>
    [Theory]
    [InlineData("curve")]
    [InlineData("multisurface")]
    [InlineData("declared_curve")]
    public async Task A_curved_polygon_is_round(string layer)
    {
        AssertByDistance(await DrawAsync(layer), (x, y) => Math.Sqrt(x * x + y * y) - 40, Red);
    }

    /// <summary>The upper half of a circle with radius 100 round 128 128, 4 pixels wide. Its ends are left out.</summary>
    [Fact]
    public async Task A_curved_line_is_round()
    {
        AssertByDistance(
            await DrawAsync("arc"),
            (x, y) =>
                y > -4 && Math.Abs(Math.Abs(x) - 100) < 6 ? 0
                : y > 0 ? 100
                : Math.Abs(Math.Sqrt(x * x + y * y) - 100) - 2,
            Blue
        );
    }

    /// <summary>The skipped polygon covers the whole picture, so drawing it would show everywhere.</summary>
    [Fact]
    public async Task A_row_with_coordinates_above_1e9_is_skipped()
    {
        Witness.AssertEqualTo(await DrawAsync("far"));
    }

    [Fact]
    public async Task Rows_with_NaN_or_infinity_do_not_harm_the_others()
    {
        var expected = new ExpectedPicture().Fill(39, 39, 81, 81, Blue).Fill(41, 41, 79, 79, Red);

        IgnoreCorners(expected, 40, 40, 80, 80).AssertEqualTo(await DrawAsync("not_finite"));
    }

    /// <summary>One triangle in a column makes ST_AsTWKB fail the whole query, unless the SQL recognises it.</summary>
    [Fact]
    public async Task Triangles_and_surfaces_are_not_drawn_and_do_not_end_the_map()
    {
        Witness.AssertEqualTo(await DrawAsync("surfaces"));
    }

    [Fact]
    public async Task All_cases_in_one_column_give_a_picture()
    {
        var map = await DrawAsync("everything");

        Assert.Equal(Pixel.Of(Green), map[192, 192]);
    }

    /// <summary>Section 1.2: <c>srid</c> overrides SRID 0.</summary>
    [Fact]
    public async Task A_table_without_SRID_is_drawn_when_the_document_names_it()
    {
        new ExpectedPicture().Fill(40, 16, 80, 56, Red).AssertEqualTo(await DrawAsync("named_srid"));
    }

    /// <summary>
    /// SRID 0 without <c>srid</c>, and an SRID that this version does not read. Both need a clear text; whether
    /// the program ends or goes on without the layer is not fixed, so only the text is checked here.
    /// </summary>
    [Theory]
    [InlineData("without_srid", "srid")]
    [InlineData("other_srid", "23036")]
    public async Task A_layer_that_cannot_be_read_is_refused_with_a_clear_text(string table, string mentions)
    {
        var document = Documents.WithLayers(
            $"  odd_layer: {{ source: city, table: mapvolt_acceptance.{table}, {Fill} }}",
            variable: "CITY_DB"
        );

        var result = await ServerProcess.ServeAsync(
            document,
            new Dictionary<string, string> { ["CITY_DB"] = database.ConnectionString },
            until: output => output.Split('\n').Any(Says)
        );

        Assert.True(result.Output.Split('\n').Any(Says), $"No line names odd_layer and '{mentions}':\n{result.Output}");

        bool Says(string line) =>
            line.Contains("odd_layer", StringComparison.Ordinal)
            && line.Contains(mentions, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<Png> DrawAsync(string layer) =>
        await (await city.GetAsync(database)).GetMapAsync(MapQuery.Of(layer));

    private static ExpectedPicture IgnoreCorners(ExpectedPicture picture, int l, int t, int r, int b) =>
        picture
            .Ignore(l - 1, t - 1, l + 1, t + 1)
            .Ignore(r - 1, t - 1, r + 1, t + 1)
            .Ignore(l - 1, b - 1, l + 1, b + 1)
            .Ignore(r - 1, b - 1, r + 1, b + 1);

    /// <summary>Checks every pixel by the distance of its centre from the edge, x and y from 128 128; near it all is free.</summary>
    private static void AssertByDistance(Png map, Func<double, double, double> distanceFromEdge, string colour)
    {
        for (var row = 0; row < map.Height; row++)
        {
            for (var column = 0; column < map.Width; column++)
            {
                var distance = distanceFromEdge(column + 0.5 - 128, row + 0.5 - 128);
                if (Math.Abs(distance) < 1)
                {
                    continue;
                }
                var expected = Pixel.Of(distance < 0 ? colour : White);
                Assert.True(
                    expected.DistanceTo(map[column, row]) <= ExpectedPicture.Tolerance,
                    $"Column {column}, row {row}: expected {expected}, got {map[column, row]}."
                );
            }
        }
    }
}
