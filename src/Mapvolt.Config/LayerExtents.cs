using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>
/// Extents from the CRS of the table to longitude and latitude and to each published CRS, cut to the area of
/// use of each (section 5). <see cref="Crs.AreaOfUse"/> is read as a <see cref="Box"/> says: in the units of
/// the CRS, east first. A table in a system that needs operations has them already.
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

    /// <summary>For a system that no table has told: its operations are looked up first.</summary>
    /// <exception cref="MapvoltException"><see cref="ErrorKind.UnknownCrs"/>: not known, or no way out of it.</exception>
    public LayerExtent OfUnconnected(string id, Box extent) =>
        Of(_projection.Connect(_projection.Resolve(id), Usable(extent), _published), extent);

    /// <summary>
    /// A box that is missing or not usable, or of which nothing has a place, is the area of use. The world is the last
    /// resort, for an area of use that has no place either.
    /// </summary>
    public LayerExtent Of(Crs crs, Box? extent)
    {
        var stored = CutToLimits(crs, Usable(extent) ?? crs.AreaOfUse) ?? crs.AreaOfUse;
        if (ToGeographic(crs, stored) is not { } geographic)
        {
            stored = crs.AreaOfUse;
            geographic = ToGeographic(crs, stored) ?? _world;
        }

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

    /// <summary>The box if it is finite and no minimum lies above its maximum. It is not cut.</summary>
    public static Box? Usable(Box? box) => box is { } given && IsBox(given) ? given : null;

    /// <summary>
    /// Many tables hold a whole country in one zone, or data beyond the area that a system was made for. So only the
    /// ends of the world cut a box in the units of its table.
    /// </summary>
    private static Box? CutToLimits(Crs table, Box box) =>
        table.IsGeographic ? Cut(box, _world)
        : SnapshotCompiler.OfferedCrs.Contains(table.Id) ? Cut(box, table.AreaOfUse)
        : box;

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
        return Usable(result);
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
