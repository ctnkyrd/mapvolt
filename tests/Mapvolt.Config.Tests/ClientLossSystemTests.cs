using System.Collections.Frozen;
using System.Collections.Immutable;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.LossWorld;

namespace Mapvolt.Config.Tests;

/// <summary>
/// WFS offers the system of the table beside the published ones, for that layer alone. No document can put a table of
/// these tests into another system, so the snapshots are changed by hand.
/// </summary>
public sealed class ClientLossSystemTests
{
    [Theory]
    [InlineData(5255, 2320, "crs roads EPSG:5255")]
    [InlineData(5254, 4326, "crs roads EPSG:5254")]
    [InlineData(5255, 3857, "crs roads EPSG:5255")]
    [InlineData(5255, 5255, "")]
    [InlineData(3857, 5255, "")] // published, so every layer keeps it
    [InlineData(4326, 2320, "")]
    public async Task A_layer_whose_table_changes_its_system_loses_the_old_one_for_WFS(int was, int now, string lost)
    {
        var before = await RoadsAsync("");

        var said = Lost(before.In(was), before.In(now));

        Assert.Equal(lost.Length == 0 ? [] : [lost], said);
    }

    [Theory]
    [InlineData("services: [wms]", "services: [wms]", "")] // WMS offers the published systems alone
    [InlineData("services: [wms]", "", "")]
    [InlineData("", "services: [wms]", "service roads Features")]
    public async Task Only_a_layer_with_WFS_before_and_after_loses_a_system(string old, string next, string lost)
    {
        var said = Lost((await RoadsAsync(old)).In(5255), (await RoadsAsync(next)).In(2320));

        Assert.Equal(lost.Length == 0 ? [] : [lost], said);
    }

    [Fact]
    public async Task A_layer_without_a_key_never_offered_its_system()
    {
        var before = await OfAsync("", ["roads: "], _ => ["name"]);

        Assert.Empty(Lost(before.In(5255), before.In(2320)));
    }

    [Fact]
    public async Task A_published_system_that_goes_is_said_once()
    {
        var before = await RoadsAsync("");
        var published = before with { PublishedCrs = [.. before.PublishedCrs, System(5255)] };

        Assert.Equal(["crs EPSG:5255"], Lost(published.In(5255), before.In(2320)));
        Assert.Empty(Lost(before.In(5255), published.In(2320))); // now every layer offers it
    }

    /// <summary>A layer that is off has no table facts, so only srid of its document can say its system.</summary>
    [Fact]
    public async Task A_layer_that_is_off_has_the_system_that_its_document_says()
    {
        var plain = await RoadsAsync("");
        var said = await RoadsAsync("srid: 2320");

        Assert.Equal(["crs roads EPSG:5255"], Lost(plain.In(5255), said.Off("roads")));
        Assert.Equal(["crs roads EPSG:2320"], Lost(said.Off("roads"), plain.In(5255)));
        Assert.Empty(Lost(plain.In(5255), plain.Off("roads")));
        Assert.Empty(Lost(plain.Off("roads"), plain.In(2320)));
    }

    [Fact]
    public async Task The_line_names_the_layer_the_system_and_the_service()
    {
        var before = await RoadsAsync("");

        var text = ClientLosses.Describe(ClientLosses.Between(before.In(5255), before.In(2320)));

        Assert.Equal("Clients lose:\n  coordinate system EPSG:5255 of roads (WFS)", text);
    }

    private static Task<Snapshot> RoadsAsync(string body) => OfAsync("", [$"roads: {body}"]);

    private static Crs System(int srid) => new($"EPSG:{srid}", false, false, 1, new Box(0, 0, 1, 1));
}

file static class SystemOfRoads
{
    /// <summary>The snapshot in which the table of roads is in this system.</summary>
    public static Snapshot In(this Snapshot snapshot, int srid)
    {
        var system = new Crs($"EPSG:{srid}", false, false, 1, new Box(0, 0, 1, 1));
        ImmutableArray<CompiledLayer> layers =
        [
            .. snapshot.InOrder.Select(l => l with { Facts = l.Facts with { Crs = system } }),
        ];
        return snapshot with { InOrder = layers, Layers = layers.ToFrozenDictionary(l => l.Definition.Name) };
    }
}
