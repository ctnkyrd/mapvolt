using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// One layer of a map. <c>Query</c> is null if nothing can be drawn: no rule is active at the scale, or the picture
/// does not touch the area of the CRS. Such a layer is not read.
/// </summary>
/// <param name="Reach">Pixels that the widest line or symbol covers beside its points.</param>
internal sealed record LayerPlan(MapLayer Layer, LayerQuery? Query, bool HasCasing, double Reach);

/// <summary>Query box, margin and rounding of each layer (section 6 of the specification).</summary>
internal sealed class MapPlanner(IProjection projection)
{
    private const double RoundingInPixels = 0.05;

    /// <summary>[estimate] For edges that bend between the points the projection looks at.</summary>
    private const double BendMargin = 0.005;

    /// <summary>True if the plan calls the projection, which needs a slot.</summary>
    public static bool NeedsSlot(MapRequest request) =>
        request.Layers.Any(l => l.Layer.Facts.Crs.Id != request.View.Crs.Id);

    public ImmutableArray<LayerPlan> Plan(MapRequest request, ICpuSlot? slot) =>
        [.. request.Layers.Select(layer => Plan(request, layer, slot))];

    private LayerPlan Plan(MapRequest request, MapLayer layer, ICpuSlot? slot)
    {
        var margin = 0.0;
        var active = false;
        var casing = false;
        foreach (var rule in layer.Style.Rules)
        {
            if (rule.FromScale <= request.ScaleDenominator && request.ScaleDenominator < rule.ToScale)
            {
                active = true;
                casing |= HasCasing(rule.Line) || HasCasing(rule.Symbol?.Outline);
                margin = Math.Max(margin, HalfWidth(rule));
            }
        }
        if (!active || TableBox(request.View, layer.Layer.Facts.Crs, margin + 1, slot) is not { } box)
        {
            return new LayerPlan(layer, null, false, 0);
        }
        var query = new LayerQuery(
            layer.Layer,
            QueryPurpose.Map,
            box,
            Filter: null,
            layer.Style,
            request.ScaleDenominator,
            RoundingInPixels * SmallestPixel(request.View, layer.Layer.Facts.Crs, slot),
            Page: null
        );
        return new LayerPlan(layer, query, casing, margin);
    }

    private static bool HasCasing(Stroke? stroke) => stroke is { CasingColor: not null, CasingWidth: > 0 };

    private static double HalfWidth(CompiledRule rule)
    {
        // The corner of a square lies further from the middle than half its size.
        var symbol = rule.Symbol is { } s ? s.Size / 2 * Math.Sqrt(2) + HalfWidth(s.Outline) : 0;
        return Math.Max(symbol, HalfWidth(rule.Line));
    }

    private static double HalfWidth(Stroke? stroke) =>
        stroke is null ? 0 : stroke.Width / 2 + (HasCasing(stroke) ? stroke.CasingWidth : 0);

    private Box? TableBox(MapView view, Crs table, double margin, ICpuSlot? slot)
    {
        var box = Widen(
            view.Box,
            margin * (view.Box.MaxX - view.Box.MinX) / view.Size.Width,
            margin * (view.Box.MaxY - view.Box.MinY) / view.Size.Height
        );
        if (table.Id == view.Crs.Id)
        {
            return box;
        }
        var found = projection.TransformBounds(slot!, view.Crs, table, box);
        if (found is null && Cut(box, view.Crs.AreaOfUse) is { } part)
        {
            found = projection.TransformBounds(slot!, view.Crs, table, part);
        }
        return found is { } f ? Widen(f, BendMargin * (f.MaxX - f.MinX), BendMargin * (f.MaxY - f.MinY)) : null;
    }

    /// <summary>
    /// The side of a pixel in table units where it is smallest. In a world map a pixel at 85 degrees north is eleven
    /// times smaller in degrees than one at the equator, so a mean would round too much there.
    /// </summary>
    private double SmallestPixel(MapView view, Crs table, ICpuSlot? slot)
    {
        var width = (view.Box.MaxX - view.Box.MinX) / view.Size.Width;
        var height = (view.Box.MaxY - view.Box.MinY) / view.Size.Height;
        if (table.Id == view.Crs.Id)
        {
            return Math.Min(width, height);
        }
        var area = Cut(view.Box, view.Crs.AreaOfUse) ?? view.Box;
        var smallest = double.PositiveInfinity;
        Span<double> points = stackalloc double[6];
        for (var i = 0; i < 9; i++)
        {
            var x = area.MinX + (area.MaxX - area.MinX) * (i % 3) / 2;
            var y = area.MinY + (area.MaxY - area.MinY) * (i / 3) / 2;
            points[0] = points[4] = x;
            points[1] = points[3] = y;
            points[2] = x + width;
            points[5] = y + height;
            if (projection.Transform(slot!, view.Crs, table, points) >= 0)
            {
                continue;
            }
            var step = Math.Min(
                double.Hypot(points[2] - points[0], points[3] - points[1]),
                double.Hypot(points[4] - points[0], points[5] - points[1])
            );
            if (step > 0 && step < smallest)
            {
                smallest = step;
            }
        }
        // No point could be transformed. An equator's degree has 111,319 m; rounding finer than needed is safe.
        return double.IsFinite(smallest) ? smallest : Math.Min(width, height) * view.Crs.MetresPerUnit / 1e6;
    }

    private static Box Widen(Box box, double x, double y) =>
        new(box.MinX - x, box.MinY - y, box.MaxX + x, box.MaxY + y);

    private static Box? Cut(Box box, Box area)
    {
        var cut = new Box(
            Math.Max(box.MinX, area.MinX),
            Math.Max(box.MinY, area.MinY),
            Math.Min(box.MaxX, area.MaxX),
            Math.Min(box.MaxY, area.MaxY)
        );
        return cut.MinX < cut.MaxX && cut.MinY < cut.MaxY ? cut : null;
    }
}
