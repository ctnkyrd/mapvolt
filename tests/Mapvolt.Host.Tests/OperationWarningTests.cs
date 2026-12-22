using System.Collections.Immutable;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Projection;
using static Mapvolt.Host.Tests.InspectionWarningTests;
using static Mapvolt.Host.Tests.LoopRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What the conversion of a table to longitude and latitude lacks reaches the log like the warnings of its inspection,
/// and after them. The projection chooses the conversion, so here <see cref="ZoneProjection"/> says what is wrong.
/// </summary>
public sealed class OperationWarningTests
{
    private const string Area =
        "Data lies beyond the area of EPSG:5254. This is normal when a whole country is kept in one zone. If not, look for rows in the wrong place or a wrong SRID. Such rows can make \"zoom to layer\" far too wide.";

    private static readonly Box _inside = new(450_000, 4_100_000, 550_000, 4_200_000);
    private static readonly Box _beyond = new(100_000, 4_100_000, 550_000, 4_200_000);

    private readonly ZoneProjection _projection = new(new ClosedFormProjection());

    private static string Rough(string crs = "EPSG:5254") =>
        $"Only a rough conversion from {crs} to longitude and latitude is known. In EPSG:3857, EPSG:4326 and CRS:84 the shapes can lie beside their real place, and nobody can say how far. Compare one known place with a base map. If it is off, publish a view that converts the table with ST_Transform, and check that one too.";

    private static string Grid(string files, string accuracy, string crs = "EPSG:5254") =>
        $"A grid file is missing for the most exact conversion from {crs} to longitude and latitude: {files}. The server uses another one{accuracy} for EPSG:3857, EPSG:4326 and CRS:84, and this version reads no grid files. If you need more accuracy, publish a view that converts the table with ST_Transform in a database that has the file.";

    private static string Part(string name) =>
        $"The conversion to longitude and latitude covers only a part of this layer: \"{name}\" was made for a smaller area. Outside it, positions in EPSG:3857, EPSG:4326 and CRS:84 can be less exact. The server chooses by the middle of the layer's extent. If another region matters more, set extent for this layer. That changes the choice and also the box that clients zoom to.";

    private static async Task<LayerFacts> In(
        Crs crs,
        LayerDefinition layer,
        Box extent,
        params ImmutableArray<string> warnings
    ) => (await Fits(layer)) with { Crs = crs, Extent = extent, Warnings = warnings };

    private static Task<LayerFacts> InZone(LayerDefinition l, Box extent, params ImmutableArray<string> warnings) =>
        In(ZoneProjection.Zone, l, extent, warnings);

    private Task<SilentRig> RunAsync(Func<LayerDefinition, Task<LayerFacts>> answer, string document = Document) =>
        SilentRig.StartAsync(document, inspect: (l, _) => answer(l), projection: _projection);

    /// <summary>The warnings at the start.</summary>
    private async Task<string[]> AtTheStartAsync(
        Func<LayerDefinition, Task<LayerFacts>> answer,
        string document = Document
    )
    {
        await using var rig = await RunAsync(answer, document);
        return [.. rig.Log.Lines.Select(l => l.Text).Where(t => t.StartsWith("Configuration: "))];
    }

    /// <summary>Others choose the names of operations and files, so signs that nobody sees stand as their numbers.</summary>
    [Fact]
    public async Task The_four_kinds_come_in_their_order_after_all_warnings_of_the_inspection()
    {
        _projection.Change = operation =>
            operation with
            {
                Name = "ED50 to\u001b[31m WGS 84\u202e (30)\n",
                Accuracy = 1.5,
                IsBallpark = true,
                CoversLayer = false,
                MissingGrids = ["a\u2028.tif", "ğ.gsb"],
            };

        var said = await AtTheStartAsync(l =>
            l.Name == "lakes" ? InZone(l, _beyond, "Something new.", Statistics("lakes"))
            : l.Name == "roads" ? In(_projection.Resolve("EPSG:3857"), l, _inside, Index("roads"))
            : Fits(l)
        );

        string[] lakes =
        [
            Statistics("lakes"),
            "Something new.",
            Rough(),
            Grid(@"a\u2028.tif, ğ.gsb", " (stated accuracy 1.5 m)"),
            Part(@"ED50 to\u001B[31m WGS 84\u202E (30)\u000A"),
            Area,
        ];
        Assert.Equal([Line("roads", Index("roads")), .. lakes.Select(text => Line("lakes", text))], said);
    }

    /// <summary>One thing is wrong, or nothing, with a table in degrees that needs a conversion.</summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("rough")]
    [InlineData("grid", null, "")]
    [InlineData("grid", 2.0, " (stated accuracy 2 m)")]
    [InlineData("grid", 0.30000000000000004, " (stated accuracy 0.3 m)")]
    [InlineData("grid", 1234.5678, " (stated accuracy 1234.568 m)")]
    [InlineData("grid", 0.001, " (stated accuracy 0.001 m)")]
    [InlineData("grid", 0.0004, "")]
    [InlineData("grid", 0.0, "")]
    [InlineData("part")]
    [InlineData("area")]
    public async Task Each_kind_stands_alone(string wrong, double? accuracy = 1, string stated = "")
    {
        const string Id = "EPSG:4230";
        _projection.Change = operation =>
            operation with
            {
                Name = "ED50 to WGS 84 (30)",
                Accuracy = accuracy,
                IsBallpark = wrong == "rough",
                CoversLayer = wrong != "part",
                MissingGrids = wrong == "grid" ? ["a.tif"] : [],
            };
        var box = new Box(wrong == "area" ? 20 : 29, 37, 33, 41);

        var said = await AtTheStartAsync(l => l.Name == "lakes" ? In(ZoneProjection.Country, l, box) : Fits(l));

        string[] texts = wrong switch
        {
            "rough" => [Rough(Id)],
            "grid" => [Grid("a.tif", stated, Id)],
            "part" => [Part("ED50 to WGS 84 (30)")],
            "area" => [Area.Replace("EPSG:5254", Id, StringComparison.Ordinal)],
            _ => [],
        };
        Assert.Equal(texts.Select(text => Line("lakes", text)), said);
    }

    /// <summary>A name ends after 100 characters, before a sign that would be cut in two. Three files are named.</summary>
    [Theory]
    [InlineData(3, "")]
    [InlineData(4, " and 1 other")]
    [InlineData(1005, " and 1,002 others")]
    public async Task Long_names_and_many_files_are_shortened(int files, string others)
    {
        var (most, start) = (new string('x', 100), new string('x', 99));
        _projection.Change = operation =>
            operation with
            {
                Name = start + "\U0001F30Dy",
                CoversLayer = false,
                MissingGrids = [most, most + "y", .. Enumerable.Range(3, files - 2).Select(i => $"{i}.tif")],
            };

        var said = await AtTheStartAsync(l => l.Name == "lakes" ? InZone(l, _inside) : Fits(l));

        // The globe has two UTF-16 units: whole or not there, it is the last sign.
        var grid = Grid($"{most}, {most}, 3.tif{others}", " (stated accuracy 1 m)");
        Assert.Equal([Line("lakes", grid), Line("lakes", Part(start))], said.Select(t => t.Replace("\U0001F30D", "")));
    }

    /// <summary>The box is then the one of the operator, and no row lies there by mistake. The rest is said.</summary>
    [Fact]
    public async Task An_extent_of_the_document_is_never_beyond_the_area()
    {
        _projection.Change = operation => operation with { IsBallpark = true };
        const string Extent = "extent: [100000, 4100000, 550000, 4200000], table: t.lakes";

        var said = await AtTheStartAsync(
            l => l.Name == "lakes" ? InZone(l, _beyond) : Fits(l),
            Document.Replace("table: t.lakes", Extent, StringComparison.Ordinal)
        );

        Assert.Equal([Line("lakes", Rough())], said);
    }

    /// <summary>No conversion is chosen for them, and their data may reach beyond the world.</summary>
    [Fact]
    public async Task Tables_in_EPSG_3857_and_EPSG_4326_give_no_line()
    {
        _projection.Change = operation => operation with { IsBallpark = true, CoversLayer = false };

        Assert.Empty(
            await AtTheStartAsync(l =>
                l.Name == "lakes"
                    ? In(_projection.Resolve("EPSG:3857"), l, new Box(-3e7, -3e7, 3e7, 3e7))
                    : In(_projection.Resolve("EPSG:4326"), l, new Box(-250, -120, 250, 120))
            )
        );
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    public async Task More_than_10_of_a_kind_are_one_line_with_the_first_in_full(int layers)
    {
        _projection.Change = operation => operation with { IsBallpark = true };

        var said = await AtTheStartAsync(l => InZone(l, _beyond), Many(layers));

        var more = More("11", "11 layers", "l2, l3, l4, l5, l6, l7, l8, l9, l10, l11 and 1 other");
        string[] texts = [Rough(), Area];
        Assert.Equal(
            layers == 10
                ? texts.SelectMany(text => Enumerable.Range(1, 10).Select(i => Line($"l{i}", text)))
                : texts.Select(text => Line("l1", text) + more),
            said
        );
    }

    /// <summary>
    /// The estimate of an extent is widened by 5% on each side. So only what lies further beyond the area counts, by the
    /// width of the extent in the west and east and by its height in the south and north. The area is 300 by 700 km.
    /// </summary>
    [Theory]
    [InlineData(340_001, 3_700_000, 540_001, 4_200_000, false)] // west, 200 km wide
    [InlineData(339_999, 3_700_000, 539_999, 4_200_000, true)]
    [InlineData(459_999, 3_700_000, 659_999, 4_200_000, false)] // east
    [InlineData(460_001, 3_700_000, 660_001, 4_200_000, true)]
    [InlineData(355_000, 3_590_001, 645_000, 3_790_001, false)] // south, 200 km high
    [InlineData(355_000, 3_589_999, 645_000, 3_789_999, true)]
    [InlineData(355_000, 4_109_999, 645_000, 4_309_999, false)] // north
    [InlineData(355_000, 4_110_001, 645_000, 4_310_001, true)]
    [InlineData(335_000, 3_565_000, 665_000, 4_335_000, false)] // a table that fills its zone, widened
    public async Task Data_counts_as_beyond_the_area_from_5_percent_on(
        double x1,
        double y1,
        double x2,
        double y2,
        bool far
    )
    {
        var box = new Box(x1, y1, x2, y2);

        var said = await AtTheStartAsync(l => l.Name == "lakes" ? InZone(l, box) : Fits(l));

        string[] expected = far ? [Line("lakes", Area)] : [];
        Assert.Equal(expected, said);
    }

    /// <summary>Both sorts of warnings share one memory: neither makes the other come again or be forgotten.</summary>
    [Fact]
    public async Task A_later_round_says_only_what_is_new_and_says_it_again_when_it_came_back()
    {
        var (index, statistics) = (Index("lakes"), Statistics("lakes"));
        Task<string[]> Round(SilentRig rig, bool isRough, string[] grids, params ImmutableArray<string> warnings)
        {
            _projection.Change = operation => operation with { IsBallpark = isRough, MissingGrids = [.. grids] };
            return RoundAsync(rig, "lakes", l => InZone(l, _inside, warnings));
        }
        _projection.Change = operation => operation with { IsBallpark = true };
        await using var rig = await RunAsync(l => l.Name == "lakes" ? InZone(l, _inside, index) : Fits(l));

        Assert.Empty(await Round(rig, true, [], index));
        Assert.Equal([Line("lakes", statistics)], await Round(rig, true, [], index, statistics));
        Assert.Equal(
            [Line("lakes", Grid("a.tif", " (stated accuracy 1 m)"))],
            await Round(rig, true, ["a.tif"], index, statistics)
        );
        Assert.Empty(await Round(rig, false, ["a.tif"], statistics));
        // Lakes is not asked, and then silent. The snapshot still has what its last answer took back.
        Assert.Empty(await RoundAsync(rig, "roads", Fits));
        Assert.Empty(await RoundAsync(rig, "lakes", Silent));
        Assert.Equal([Line("lakes", index)], await Round(rig, false, ["a.tif"], index, statistics));
        Assert.Equal([Line("lakes", Rough())], await Round(rig, true, ["a.tif"], index, statistics));
    }

    /// <summary>Every ANALYZE moves an estimate a little. No text holds a number of it.</summary>
    [Fact]
    public async Task Another_extent_beyond_the_area_is_no_news()
    {
        Task<string[]> Round(SilentRig rig, Box box) => RoundAsync(rig, "lakes", l => InZone(l, box));
        await using var rig = await RunAsync(l => l.Name == "lakes" ? InZone(l, _beyond) : Fits(l));

        Assert.Empty(await Round(rig, _beyond with { MinX = 98_765, MaxY = 4_212_345 }));
        Assert.Empty(await Round(rig, _inside));
        Assert.Equal([Line("lakes", Area)], await Round(rig, _beyond));
    }

    /// <summary>A layer that is not drawn has no conversion. One that returns says what is new, and nothing twice.</summary>
    [Fact]
    public async Task A_layer_is_warned_about_when_it_answers_and_is_drawn()
    {
        static async Task<LayerFacts> NoColumn(LayerDefinition l) =>
            (await MissesColumn(l)) with
            {
                Crs = ZoneProjection.Zone,
                Extent = _beyond,
            };
        static Task<LayerFacts> Beyond(LayerDefinition l) => InZone(l, _beyond);
        _projection.Change = operation => operation with { IsBallpark = true };
        await using var rig = await RunAsync(l => l.Name == "lakes" ? Silent(l) : Fits(l));
        Assert.DoesNotContain(rig.Log.Lines, l => l.Text.Contains(Rough(), StringComparison.Ordinal));

        string[] both = [Line("lakes", Rough()), Line("lakes", Area)];
        Assert.Equal(both, await RoundAsync(rig, "lakes", Beyond));
        Assert.Empty(await RoundAsync(rig, "lakes", Silent));
        Assert.Empty(await RoundAsync(rig, "lakes", Beyond));
        Assert.Empty((await RoundAsync(rig, "lakes", NoColumn)).Intersect(both));
        Assert.DoesNotContain("lakes", rig.State.Current!.Layers.Keys);
        Assert.Empty(await RoundAsync(rig, "lakes", Beyond));
        Assert.Contains("lakes", rig.State.Current!.Layers.Keys);
    }
}
