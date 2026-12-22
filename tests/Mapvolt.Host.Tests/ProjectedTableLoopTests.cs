using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Projection;
using static Mapvolt.Host.Tests.LoopRig;
using static Mapvolt.Host.Tests.SilentRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A drawn table in a zone has operations, and a new inspection of it has none. That alone is no news: the loop does
/// not read the table again, and Capabilities stay as long as the snapshot is the same object.
/// </summary>
public sealed class ProjectedTableLoopTests
{
    [Theory]
    [InlineData(true)] // the layer is inspected again
    [InlineData(false)] // its source is asked one question
    public async Task The_same_projected_table_gives_no_new_snapshot(bool isStale)
    {
        static async Task<LayerFacts> InZone(LayerDefinition layer) =>
            (await Fits(layer)) with
            {
                Crs = ZoneProjection.Zone,
                Extent = layer.Extent ?? new Box(450_000, 4_100_000, 550_000, 4_200_000),
            };
        await using var rig = await StartAsync(
            inspect: (layer, _) => InZone(layer),
            projection: new ZoneProjection(new ClosedFormProjection())
        );
        var before = rig.State.Current!;
        Assert.Equal(3, before.InOrder.Length);
        Assert.All(before.InOrder, layer => Assert.Single(layer.Facts.Crs.Operations));
        var error = Silent();
        rig.Read = (_, _) =>
            Throws(isStale ? new MapvoltException(error.Kind, "It has changed.") { StaleLayer = "lakes" } : error);
        await rig.MapAsync("lakes");

        await rig.StepAsync(12);

        var again = rig.Inspections.Where(i => i.At > 0).ToArray();
        Assert.Equal(!isStale, Assert.Single(again).IsQuestion);
        Assert.Same(before, rig.State.Current);
    }
}
