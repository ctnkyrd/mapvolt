using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>
/// The hash of what an overview depends on (section 2.2): where the rows come from, which rows, the set of conditions,
/// and the parts of the styles that decide the classes. Colour, width, dash, opacity, symbol, title and scale ranges
/// are not part of it.
/// </summary>
/// <remarks>
/// A hash can only be equal or not. It is therefore a little too strict in one case of the table of section 2.2:
/// removing a condition changes it, where the table says "no rebuild".
/// </remarks>
internal static class BuildDigest
{
    public static string Of(LayerModel layer, LayerFacts facts, ImmutableArray<RowFilter> conditions)
    {
        var d = layer.Definition;
        var c = new Canonical()
            .Tag("build")
            .Str(d.Source)
            .Str(d.Table)
            .Str(d.Geometry)
            .Int(d.Srid)
            .Str(facts.Crs.Id)
            .Str(d.Filter is null ? null : Canonical.Filter(d.Filter))
            .Int((long)d.Overview)
            .Int(d.FinestLevel);

        // The set of conditions, not their order.
        foreach (var condition in conditions.Select(Canonical.Filter).Order(StringComparer.Ordinal))
        {
            c.Tag("when").Raw(condition);
        }

        var polygons = facts.OnlyKind is not (GeometryKind.Line or GeometryKind.Point);
        if (polygons && layer.Styles.Length > 0)
        {
            // The visible share of overlapping polygons depends on the order of the rules of the default style.
            // Not known (null) counts as overlapping.
            if (facts.PolygonsOverlap != false)
            {
                var style = layer.Styles.FirstOrDefault(s => s.Name == "default") ?? layer.Styles[0];
                c.Tag("order");
                foreach (var rule in style.Rules)
                {
                    c.Str(rule.When is null ? null : Canonical.Filter(rule.When));
                }
            }

            // Outlines that differ between rules need one plane per class. Then every change of an outline is a rebuild.
            var outlines = layer
                .Styles.SelectMany(s => s.Rules)
                .Select(r => r.Line)
                .Where(l => l is not null)
                .Select(l => (l!.Color, l.Width))
                .Distinct()
                .Count();
            if (outlines > 1)
            {
                c.Tag("outlines");
                foreach (var style in layer.Styles.OrderBy(s => s.Name, StringComparer.Ordinal))
                {
                    foreach (var rule in style.Rules)
                    {
                        c.Str(rule.When is null ? null : Canonical.Filter(rule.When))
                            .Colour(rule.Line?.Color)
                            .Real(rule.Line?.Width ?? 0);
                    }
                }
            }
        }

        return Canonical.Hash(c.ToString());
    }
}
