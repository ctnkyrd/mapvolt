using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Tables in a system that needs an operation. The compiler connects the system before it computes an extent;
/// <see cref="ZoneProjection"/> fails a test that forgets it. The boxes in EPSG:3857 come from PostGIS 3.7.
/// </summary>
public sealed class ProjectedTableTests
{
    private const double Edge = 20037508.342789244;
    private static readonly Box _inside = new(450_000, 4_100_000, 550_000, 4_200_000);
    private const string Degrees = "29.500 41.000 30.500 42.000";
    private const string Inside = $"{Degrees}, 3283924.978 5012341.664 3395244.469 5160979.444, {Degrees}, {Degrees}";

    private readonly ZoneProjection _projection = new(new FakeProjection());

    private static LayerFacts In(Crs crs, Box? extent) => Facts(RowsNow) with { Crs = crs, Extent = extent };

    private async Task<ActiveResult> Active(
        string layers,
        Func<LayerDefinition, LayerFacts> answer,
        Dictionary<string, LayerFacts>? known = null
    )
    {
        var world = new SilentSourceWorld { Answer = answer };
        var ct = TestContext.Current.CancellationToken;
        var result = await SnapshotCompiler.CompileActiveAsync(Parse(Head + layers), 1, world, _projection, ct, known);
        Bare(result.Snapshot);
        return result;
    }

    private async Task<CompileResult> New(
        string layers,
        Func<LayerDefinition, LayerFacts> answer,
        RunningConfiguration? running = null
    )
    {
        var world = new SilentSourceWorld { Answer = answer };
        var ct = TestContext.Current.CancellationToken;
        return await SnapshotCompiler.CompileAsync(Parse(Head + layers), 1, world, _projection, ct, running);
    }

    /// <summary>What is published has no operations. Equality leaves them out, so every place is looked at.</summary>
    private static void Bare(Snapshot snapshot)
    {
        var extents = snapshot.InOrder.Select(l => l.Extent).Concat(snapshot.Unavailable.Select(l => l.Extent));
        var published = extents.SelectMany(e => e?.Published ?? []).Select(p => p.Crs).Concat(snapshot.PublishedCrs);
        Assert.All(published, crs => Assert.Empty(crs.Operations));
        Assert.Equal(SnapshotCompiler.OfferedCrs, snapshot.PublishedCrs.Select(crs => crs.Id));
    }

    /// <summary>The geographic box, and one for each published system.</summary>
    private static string Text(LayerExtent? extent) =>
        extent is null
            ? "not known"
            : string.Join(
                ", ",
                extent
                    .Published.Select(p => p.Box)
                    .Prepend(extent.Geographic)
                    .Select(b => FormattableString.Invariant($"{b.MinX:F3} {b.MinY:F3} {b.MaxX:F3} {b.MaxY:F3}"))
            );

    // ---- the ways to an extent ----

    [Fact]
    public async Task A_table_that_fits_is_connected_and_keeps_its_operation()
    {
        var active = await Active(Layer("lakes"), _ => In(ZoneProjection.Zone, _inside));
        var created = await New(Layer("lakes"), _ => In(ZoneProjection.Zone, _inside));

        Bare(created.Snapshot!);
        foreach (var layer in new[] { active.Snapshot.Layers["lakes"], created.Snapshot!.Layers["lakes"] })
        {
            Assert.Equal(Inside, Text(layer.Extent));
            Assert.Equal("EPSG:4326", Assert.Single(layer.Facts.Crs.Operations).To);
            Assert.Equal(_inside, layer.Facts.Extent);
        }
        Assert.Contains((ZoneProjection.Zone.Id, _inside), _projection.Connected);
        Assert.Empty(active.Warnings); // what an operation is worth is not said here
    }

    /// <summary>The facts of a table without the column that the layer needs, and those of the document alone.</summary>
    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "    srid: 5254\n    extent: [450000, 4100000, 550000, 4200000]\n")]
    public async Task The_system_of_an_unavailable_layer_is_connected(bool answers, string body)
    {
        var rejected = In(ZoneProjection.Zone, _inside) with { Columns = OtherColumns.Columns };

        var result = await Active(Layer("lakes", body: body + NeedsClass) + Layer("ponds"), l =>
            l.Name == "ponds" ? Facts(RowsNow)
            : answers ? rejected
            : throw Refusal(l)
        );

        Assert.Equal(Inside, Text(Assert.Single(result.Snapshot.Unavailable).Extent));
        Assert.Equal(["lakes"], result.Misfits);
        Assert.Contains((ZoneProjection.Zone.Id, _inside), _projection.Connected);
    }

    /// <summary>The facts of a round go into the next one, with the operation that they have.</summary>
    [Fact]
    public async Task Facts_that_go_from_round_to_round_stay_the_same()
    {
        var first = await Active(Layer("lakes"), _ => In(ZoneProjection.Zone, _inside));
        var last = first;
        var away = new MapvoltException(ErrorKind.SourceUnavailable, "Away.");
        for (var round = 0; round < 3; round++)
        {
            var known = last.Snapshot.InOrder.ToDictionary(l => l.Definition.Name, l => l.Facts);
            last = await Active(Layer("lakes"), _ => throw away, known);
        }

        Assert.Equal(Dump(first.Snapshot), Dump(last.Snapshot));
        Assert.Single(_projection.Connected); // the operation is not chosen again
    }

    // ---- the boxes ----

    /// <summary>Two layers in one system can need two operations. Without an extent, the area of use is taken.</summary>
    [Fact]
    public async Task Each_layer_has_the_operation_of_its_own_extent()
    {
        var east = new Box(950_000, 4_100_000, 1_050_000, 4_200_000);

        var extents = new Dictionary<string, Box?>
        {
            ["a"] = _inside,
            ["b"] = east,
            ["c"] = null,
        };
        var text = Layer("a") + Layer("b") + Layer("c");
        var result = await Active(text, l => In(ZoneProjection.Zone, extents[l.Name]));

        var layers = result.Snapshot.Layers;
        Assert.Equal(["0", "-1", "0"], result.Snapshot.InOrder.Select(l => l.Facts.Crs.Operations.Single().Definition));
        Assert.Equal(Inside, Text(layers["a"].Extent));
        Assert.Equal(new Box(33.5, 41, 34.5, 42), layers["b"].Extent.Geographic);
        Assert.Equal(new Box(28.5, 36, 31.5, 43), layers["c"].Extent.Geographic);
    }

    /// <summary>Many tables hold a whole country in one zone. Only the ends of the world cut a box.</summary>
    [Fact]
    public async Task The_box_of_a_projected_table_is_not_cut_to_its_zone()
    {
        var country = new Box(100_000, 3_500_000, 800_000, 4_400_000);
        var beyond = new Box(-21_000_000, -9_500_000, 16_000_000, 9_500_000);

        var result = await Active(Layer("country") + Layer("beyond"), l =>
            In(ZoneProjection.Zone, l.Name == "country" ? country : beyond)
        );

        const string Whole = "26.000 35.000 33.000 44.000";
        Assert.Equal(
            $"{Whole}, 2894306.761 4163881.144 3673543.196 5465442.183, {Whole}, {Whole}",
            Text(result.Snapshot.Layers["country"].Extent)
        );
        const string World = "-180.000 -90.000 180.000 90.000";
        const string Square = "-20037508.343 -20037508.343 20037508.343 20037508.343"; // of EPSG:3857
        Assert.Equal($"{World}, {Square}, {World}, {World}", Text(result.Snapshot.Layers["beyond"].Extent));
        Assert.Equal([country, beyond], _projection.Connected.Select(c => c.Extent!.Value)); // raw, for the operation
    }

    /// <summary>Degrees are no exception: the area of use of the system cuts nothing, only the ends of the world do.</summary>
    [Fact]
    public async Task The_box_of_a_table_in_other_degrees_is_cut_only_at_the_ends_of_the_world()
    {
        var box = new Box(-200, 40, 60, 95);

        var result = await Active(Layer("lakes"), _ => In(ZoneProjection.Country, box));

        const string Cut = "-180.000 40.000 60.000 90.000";
        const string Metres = "-20037508.343 4865942.280 6679169.448 20037508.343";
        Assert.Equal($"{Cut}, {Metres}, {Cut}, {Cut}", Text(result.Snapshot.Layers["lakes"].Extent));
        Assert.Contains((ZoneProjection.Country.Id, box), _projection.Connected);
    }

    /// <summary>
    /// Nothing of the first box has a place, and the others are no boxes, which the projection never sees. The area of
    /// use stands for all of them, for a layer that is drawn and for one that does not fit.
    /// </summary>
    [Theory]
    [InlineData(9_100_000, 9_200_000, true)]
    [InlineData(double.NaN, 4_200_000, false)]
    [InlineData(4_100_000, double.PositiveInfinity, false)]
    [InlineData(4_200_000, 4_100_000, false)]
    public async Task A_box_that_cannot_be_used_counts_as_the_area_of_use(double south, double north, bool isBox)
    {
        var box = new Box(450_000, south, 550_000, north);
        var facts = In(ZoneProjection.Zone, box);

        var result = await Active(Layer("drawn") + Layer("off", body: NeedsClass), l =>
            l.Name == "drawn" ? facts : facts with { Columns = OtherColumns.Columns }
        );

        const string Zone = "28.500 36.000 31.500 43.000";
        const string Expected = $"{Zone}, 3172605.488 4300621.372 3506563.960 5311971.847, {Zone}, {Zone}";
        Assert.Equal(Expected, Text(result.Snapshot.Layers["drawn"].Extent));
        Assert.Equal(Expected, Text(Assert.Single(result.Snapshot.Unavailable).Extent));
        Assert.Equal(2, _projection.Connected.Count);
        Assert.All(_projection.Connected, c => Assert.Equal(isBox ? box : null, c.Extent));
        Assert.True(!isBox || result.Snapshot.Layers["drawn"].Facts.Extent == box); // as the table gave it
    }

    /// <summary>The tables of today: every bit is what the formulas and the old limits give, and there is no operation.</summary>
    [Fact]
    public async Task Tables_in_EPSG_3857_and_EPSG_4326_stay_as_they_are()
    {
        var (metres, degrees) = (new Box(-3e7, 4_812_345.678, 3_300_000.1, 3e7), new Box(-200, 40.1, 33.3, 95));

        var result = await Active(Layer("metres") + Layer("degrees"), l =>
            l.Name == "metres" ? In(FakeProjection.Mercator, metres) : In(FakeProjection.Wgs84, degrees)
        );

        var (a, b) = (result.Snapshot.Layers["metres"], result.Snapshot.Layers["degrees"]);
        var south = FakeProjection.Lat(4_812_345.678);
        var inDegrees = new Box(-180, south, FakeProjection.Lon(3_300_000.1), FakeProjection.Lat(Edge));
        Assert.Equal([new Box(-Edge, 4_812_345.678, 3_300_000.1, Edge), inDegrees, inDegrees], Boxes(a));
        Assert.Equal(inDegrees, a.Extent.Geographic);
        var cut = new Box(-180, 40.1, 33.3, 90);
        var (west, top) = (FakeProjection.X(-180), FakeProjection.Y(FakeProjection.Lat(Edge)));
        var inMetres = new Box(west, FakeProjection.Y(40.1), FakeProjection.X(33.3), Math.Min(top, Edge));
        Assert.Equal([inMetres, cut, cut], Boxes(b));
        Assert.Equal(cut, b.Extent.Geographic);
        Assert.All([a, b], l => Assert.Empty(l.Facts.Crs.Operations));
        Assert.Equal([metres, degrees], [a.Facts.Extent, b.Facts.Extent]);

        static IEnumerable<Box> Boxes(CompiledLayer layer) => layer.Extent.Published.Select(p => p.Box);
    }

    // ---- no way ----

    /// <summary>A table that fits otherwise, one that does not, and the document alone.</summary>
    [Theory]
    [InlineData("fits", "")]
    [InlineData("other columns", "")]
    [InlineData("refused", "    srid: 5257\n    extent: [450000, 4100000, 550000, 4200000]\n")]
    public async Task A_layer_without_a_way_does_not_fit_and_the_others_go_on(string answer, string body)
    {
        var facts = In(ZoneProjection.NoWay, _inside);
        LayerFacts Answer(LayerDefinition layer) =>
            layer.Name != "lost" ? In(ZoneProjection.Zone, _inside)
            : answer == "refused" ? throw Refusal(layer)
            : answer == "fits" ? facts
            : facts with { Columns = OtherColumns.Columns };
        var layers = Layer("lakes") + Layer("lost", body: body + NeedsClass) + Layer("ponds");

        var active = await Active(layers, Answer);
        var created = await New(layers, Answer);

        Assert.Equal(["lakes", "ponds"], active.Snapshot.InOrder.Select(l => l.Definition.Name));
        Assert.All(active.Snapshot.InOrder, l => Assert.Equal(Inside, Text(l.Extent)));
        var lost = Assert.Single(active.Snapshot.Unavailable);
        Assert.Equal((DoesNotFit, "not known"), (lost.Reason, Text(lost.Extent)));
        Assert.Equal(["lost"], active.Misfits);
        Assert.Equal(["lost"], active.Unchecked);
        Assert.False(created.IsValid);
        Assert.Equal(created.Errors, active.Errors);
        Assert.All(active.Errors, e => Assert.StartsWith("layers.lost", e.Path, StringComparison.Ordinal));
        // The missing way is said only of a table that fits otherwise. What else is wrong is not replaced by it.
        var message = Assert.Single(active.Errors).Message;
        Assert.Equal(answer == "fits", message.Contains("'EPSG:5257' to 'EPSG:4326'", StringComparison.Ordinal));
        Assert.Equal(answer == "other columns", message.Contains("\"class\"", StringComparison.Ordinal));

        // While it runs like this, the layer stops no other change.
        var running = new RunningConfiguration(Parse(Head + layers), active.Snapshot);
        var next = await New(layers + Layer("new"), Answer, running);
        Assert.Equal(["lakes", "ponds", "new"], next.Snapshot?.InOrder.Select(l => l.Definition.Name));
    }
}
