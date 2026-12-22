using System.Collections.Immutable;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>What the snapshot carries besides the styles: published CRS, document order, and the extents.</summary>
public sealed class SnapshotShapeTests
{
    private const double Edge = 20037508.342789244;
    private const string Head = "version: 1\nsources:\n  c: { type: postgis, connection: env:A }\nlayers:\n";

    private static string Layer(string name) => $"  {name}:\n    source: c\n    table: {name}\n";

    private static FakeSource Source(params (string Table, Crs Crs, Box? Extent)[] tables) =>
        new()
        {
            Behaviour = (layer, _) =>
            {
                var (_, crs, extent) = tables.FirstOrDefault(t => t.Table == layer.Table);
                return ValueTask.FromResult(
                    FakeSource.Facts([]) with
                    {
                        Crs = crs ?? FakeProjection.Mercator,
                        Extent = extent,
                    }
                );
            },
        };

    private static async Task<(CompileResult Result, FakeProjection Projection)> Compile(string text, FakeSource source)
    {
        var parsed = ConfigurationDocument.Parse(text);
        Assert.True(parsed.IsValid, string.Join("\n", parsed.Errors));
        var projection = new FakeProjection();
        var result = await SnapshotCompiler.CompileAsync(
            parsed.Document,
            1,
            new FakeSources(source),
            projection,
            TestContext.Current.CancellationToken
        );
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        return (result, projection);
    }

    private static void Near(Box expected, Box actual, double tolerance)
    {
        Assert.Equal(expected.MinX, actual.MinX, tolerance);
        Assert.Equal(expected.MinY, actual.MinY, tolerance);
        Assert.Equal(expected.MaxX, actual.MaxX, tolerance);
        Assert.Equal(expected.MaxY, actual.MaxY, tolerance);
    }

    private static readonly Crs[] _offered = [FakeProjection.Mercator, FakeProjection.Wgs84, FakeProjection.Crs84];

    private static Box Published(CompiledLayer layer, string crs = "EPSG:3857") =>
        Assert.Single(layer.Extent.Published, published => published.Crs.Id == crs).Box;

    [Fact]
    public async Task Three_systems_are_published_and_EPSG_3857_is_the_default()
    {
        var (result, _) = await Compile(Head + Layer("a"), Source());

        Assert.Equal(_offered, result.Snapshot!.PublishedCrs);
        Assert.Equal(_offered, result.Snapshot.Layers["a"].Extent.Published.Select(published => published.Crs));
    }

    [Fact]
    public async Task A_document_without_layers_still_publishes_them()
    {
        var (result, _) = await Compile("version: 1\n", Source());

        Assert.Equal(_offered, result.Snapshot!.PublishedCrs);
        Assert.Empty(result.Snapshot.InOrder);
    }

    [Fact]
    public async Task Layers_come_in_the_order_of_the_document_and_by_name_they_are_the_same_layers()
    {
        var names = new[] { "zeta", "alpha", "mid", "Beta", "_x" };

        var (result, _) = await Compile(Head + string.Concat(names.Select(Layer)), Source());

        var snapshot = result.Snapshot!;
        Assert.Equal(names, snapshot.InOrder.Select(layer => layer.Definition.Name));
        Assert.All(snapshot.InOrder, layer => Assert.Same(layer, snapshot.Layers[layer.Definition.Name]));
        Assert.Equal(names.Length, snapshot.Layers.Count);
    }

    [Fact]
    public async Task Extents_are_cut_to_the_area_of_use()
    {
        // PostGIS: the world of EPSG:3857 ends at 85.0511287798066 degrees.
        var source = Source(
            ("world", FakeProjection.Wgs84, new Box(-200, -90, 180, 90)),
            ("unknown", FakeProjection.Mercator, null),
            ("broken", FakeProjection.Wgs84, new Box(double.NaN, 0, 1, 1))
        );

        var (result, _) = await Compile(Head + Layer("world") + Layer("unknown") + Layer("broken"), source);

        var layers = result.Snapshot!.Layers;
        foreach (var name in new[] { "world", "unknown", "broken" })
        {
            Near(new Box(-Edge, -Edge, Edge, Edge), Published(layers[name]), 1e-6);
        }

        foreach (var crs in new[] { "EPSG:4326", "CRS:84" })
        {
            Near(new Box(-180, -90, 180, 90), Published(layers["world"], crs), 0);
            Near(new Box(-180, -85.0511287798066, 180, 85.0511287798066), Published(layers["unknown"], crs), 1e-10);
        }
        Near(new Box(-180, -90, 180, 90), layers["world"].Extent.Geographic, 0);
        Near(new Box(-180, -85.0511287798066, 180, 85.0511287798066), layers["unknown"].Extent.Geographic, 1e-10);
    }

    [Fact]
    public async Task A_layer_in_the_published_CRS_keeps_its_own_box()
    {
        var source = Source(("a", FakeProjection.Mercator, new Box(3200000, 4800000, 3300000, 5050000)));

        var (result, _) = await Compile(Head + Layer("a"), source);

        var layer = result.Snapshot!.Layers["a"];
        Near(new Box(3200000, 4800000, 3300000, 5050000), Published(layer), 0);
        Near(
            new Box(
                FakeProjection.Lon(3200000),
                FakeProjection.Lat(4800000),
                FakeProjection.Lon(3300000),
                FakeProjection.Lat(5050000)
            ),
            layer.Extent.Geographic,
            1e-9
        );
    }

    [Fact]
    public async Task A_box_without_area_stays_as_it_is_and_the_widening_is_left_to_the_protocols()
    {
        var source = Source(
            ("metres", FakeProjection.Mercator, new Box(100, 200, 100, 200)),
            ("degrees", FakeProjection.Wgs84, new Box(30, 40, 30, 41))
        );

        var (result, _) = await Compile(Head + Layer("metres") + Layer("degrees"), source);

        var layers = result.Snapshot!.Layers;
        Near(new Box(100, 200, 100, 200), Published(layers["metres"]), 0);
        Near(new Box(30, 40, 30, 41), Published(layers["degrees"], "EPSG:4326"), 0);
        Near(new Box(30, 40, 30, 41), layers["degrees"].Extent.Geographic, 0);
    }

    [Fact]
    public async Task A_layer_that_does_not_touch_the_area_of_use_of_a_system_has_no_box_in_it()
    {
        // North of 85.05 degrees there is no EPSG:3857.
        var source = Source(("pole", FakeProjection.Wgs84, new Box(0, 89, 10, 90)));

        var (result, _) = await Compile(Head + Layer("pole"), source);

        var layer = result.Snapshot!.Layers["pole"];
        Assert.Equal(_offered[1..], layer.Extent.Published.Select(published => published.Crs));
        Near(new Box(0, 89, 10, 90), layer.Extent.Geographic, 0);
    }

    [Fact]
    public async Task One_borrowed_slot_serves_all_layers_and_is_given_back()
    {
        var text = new StringBuilder(Head);
        for (var i = 0; i < 50; i++)
        {
            text.Append(Layer($"l{i}"));
        }

        var (_, projection) = await Compile(text.ToString(), Source(("l1", FakeProjection.Wgs84, new Box(0, 0, 1, 1))));

        Assert.Equal(1, projection.StatesCreated);
        Assert.Equal(0, projection.StatesAlive);
    }

    [Fact]
    public async Task The_slot_is_given_back_also_when_the_document_has_errors()
    {
        var text = Head + Layer("a") + "    filter: { nope: 1 }\n";
        var parsed = ConfigurationDocument.Parse(text);
        var projection = new FakeProjection();

        var result = await SnapshotCompiler.CompileAsync(
            parsed.Document!,
            1,
            new FakeSources(new FakeSource().AddTable("a", ("x", AttributeType.Text))),
            projection,
            TestContext.Current.CancellationToken
        );

        Assert.False(result.IsValid);
        Assert.Equal(0, projection.StatesAlive);
    }

    [Fact]
    public async Task The_order_of_layers_changes_the_digest_of_the_snapshot_and_not_the_build_digest_of_a_layer()
    {
        var one = Head + Layer("a") + Layer("b");
        var two = Head + Layer("b") + Layer("a");

        var (first, _) = await Compile(one, Source());
        var (second, _) = await Compile(two, Source());

        Assert.NotEqual(first.Snapshot!.Digest, second.Snapshot!.Digest);
        Assert.Equal(first.Snapshot.Layers["a"].BuildDigest, second.Snapshot.Layers["a"].BuildDigest);
        Assert.Equal(first.Snapshot.Layers["b"].BuildDigest, second.Snapshot.Layers["b"].BuildDigest);
        Assert.Equal(ImmutableArray.Create("b", "a"), second.Snapshot.InOrder.Select(l => l.Definition.Name));
    }
}
