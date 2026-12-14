using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms;

/// <summary>
/// What is about WMS in the boxes of Capabilities. The boxes themselves are computed with the snapshot
/// (<see cref="LayerExtent"/>); here they are widened where the standard wants an area, and joined for the root layer.
/// </summary>
internal static class WmsExtents
{
    private static readonly Box _world = new(-180, -90, 180, 90);

    /// <summary>
    /// "A Bounding Box shall not have zero area" (OGC 06-042, 6.7.4). A table with one point, or with points on
    /// one line, gets 1 m or 0.0001 degree. So does a side that is shorter than that: an estimated extent of one point
    /// can be a millionth of a metre wide, and GetMap refuses such a box. The result stays inside the area of use.
    /// </summary>
    public static LayerExtent WithArea(LayerExtent extent) =>
        new(
            WithArea(extent.Geographic, 0.0001 / 2, _world),
            [
                .. extent.Published.Select(published => new PublishedBox(
                    published.Crs,
                    WithArea(
                        published.Box,
                        (published.Crs.IsGeographic ? 0.0001 : 1 / published.Crs.MetresPerUnit) / 2,
                        published.Crs.AreaOfUse
                    )
                )),
            ]
        );

    /// <summary>The box around all layers, for the root. Without layers: the area of use of each published CRS.</summary>
    public static LayerExtent Around(IReadOnlyCollection<LayerExtent> layers, ImmutableArray<Crs> published)
    {
        Box? geographic = null;
        foreach (var layer in layers)
        {
            geographic = Join(geographic, layer.Geographic);
        }

        var boxes = ImmutableArray.CreateBuilder<PublishedBox>(published.Length);
        foreach (var crs in published)
        {
            Box? box = null;
            foreach (var part in layers.SelectMany(layer => layer.Published).Where(part => part.Crs.Id == crs.Id))
            {
                box = Join(box, part.Box);
            }

            boxes.Add(new PublishedBox(crs, box ?? crs.AreaOfUse));
        }

        return new LayerExtent(geographic ?? _world, boxes.ToImmutable());
    }

    private static Box WithArea(Box box, double half, Box area)
    {
        var x = Math.Max(0, half - (box.MaxX - box.MinX) / 2);
        var y = Math.Max(0, half - (box.MaxY - box.MinY) / 2);
        return new Box(
            Math.Max(box.MinX - x, area.MinX),
            Math.Max(box.MinY - y, area.MinY),
            Math.Min(box.MaxX + x, area.MaxX),
            Math.Min(box.MaxY + y, area.MaxY)
        );
    }

    private static Box Join(Box? known, Box next) =>
        known is { } box
            ? new Box(
                Math.Min(box.MinX, next.MinX),
                Math.Min(box.MinY, next.MinY),
                Math.Max(box.MaxX, next.MaxX),
                Math.Max(box.MaxY, next.MaxY)
            )
            : next;
}
