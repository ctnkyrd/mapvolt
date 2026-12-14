using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>
/// Extents from the CRS of the table to longitude and latitude and to each published CRS, cut to the area of
/// use of each (section 5). <see cref="Crs.AreaOfUse"/> is read as a <see cref="Box"/> says: in the units of
/// the CRS, east first.
/// </summary>
internal sealed class LayerExtents
{
    private static readonly Box _world = new(-180, -90, 180, 90);

    private readonly IProjection _projection;
    private readonly ICpuSlot _slot;
    private readonly Crs _geographic;
    private readonly ImmutableArray<Crs> _published;

    public LayerExtents(IProjection projection, ICpuSlot slot, ImmutableArray<Crs> published)
    {
        _projection = projection;
        _slot = slot;
        _geographic = projection.Resolve("EPSG:4326");
        _published = published;
    }

    public LayerExtent Of(LayerFacts facts) => Of(facts.Crs, facts.Extent);

    /// <summary>A box that is missing or not usable is the area of use.</summary>
    public LayerExtent Of(Crs crs, Box? extent)
    {
        var known = extent is { } given && IsBox(given) ? given : crs.AreaOfUse;
        var stored = Cut(known, crs.AreaOfUse) ?? crs.AreaOfUse;
        var geographic = ToGeographic(crs, stored) ?? _world;

        var published = ImmutableArray.CreateBuilder<PublishedBox>(_published.Length);
        foreach (var target in _published)
        {
            if (ToPublished(crs, stored, geographic, target) is { } part)
            {
                published.Add(new PublishedBox(target, part));
            }
        }
        return new LayerExtent(geographic, published.ToImmutable());
    }

    private Box? ToGeographic(Crs from, Box box) => Cut(Transform(from, _geographic, box), _world);

    private Box? ToPublished(Crs stored, Box box, Box geographic, Crs target)
    {
        if (stored.Id == target.Id)
        {
            return box;
        }
        // Cut before the transformation: a pole has no place in EPSG:3857.
        var usable = ToGeographic(target, target.AreaOfUse) is { } area ? Cut(geographic, area) : null;
        return usable is { } part ? Cut(Transform(_geographic, target, part), target.AreaOfUse) : null;
    }

    private Box? Transform(Crs from, Crs to, Box box)
    {
        var result = from.Id == to.Id ? box : _projection.TransformBounds(_slot, from, to, box);
        return result is { } found && IsBox(found) ? found : null;
    }

    private static bool IsBox(Box box) =>
        double.IsFinite(box.MinX)
        && double.IsFinite(box.MinY)
        && double.IsFinite(box.MaxX)
        && double.IsFinite(box.MaxY)
        && box.MinX <= box.MaxX
        && box.MinY <= box.MaxY;

    private static Box? Cut(Box? box, Box area)
    {
        if (box is not { } b)
        {
            return null;
        }
        var cut = new Box(
            Math.Max(b.MinX, area.MinX),
            Math.Max(b.MinY, area.MinY),
            Math.Min(b.MaxX, area.MaxX),
            Math.Min(b.MaxY, area.MaxY)
        );
        return IsBox(cut) ? cut : null;
    }
}
