using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

internal sealed partial class Binder
{
    private const double MaxPixels = 1000; // widths, sizes and dash lengths [estimate]

    private ImmutableArray<StyleModel> BindStyles(Node node, string path, List<ColumnUse> uses)
    {
        var result = ImmutableArray.CreateBuilder<StyleModel>();
        if (Open(node, path, null) is not { } styles)
        {
            return [];
        }

        if (styles.Entries.Count == 0)
        {
            errors.Add(
                node.At,
                path,
                $"{path}: no style. Write at least one, or leave `styles` out for a default style."
            );
        }

        foreach (var entry in styles.Entries)
        {
            var stylePath = $"{path}.{Display.Clip(entry.Key.Value)}";
            var nameOk = CheckName(entry.Key, stylePath, "style");
            if (BindStyle(entry.Key.Value, entry.Value, stylePath, uses) is { } style && nameOk)
            {
                result.Add(style);
            }
        }

        return result.ToImmutable();
    }

    private StyleModel? BindStyle(string name, Node node, string path, List<ColumnUse> uses)
    {
        if (Open(node, path, ["opacity", "rules"]) is not { } section)
        {
            return null;
        }

        var opacity = 1f;
        if (section.Get("opacity") is { } opacityNode)
        {
            opacity = (float)(
                ReadNumber(opacityNode, section.PathOf("opacity"), 0, false, 1, "the opacity of the layer") ?? 1
            );
        }

        var rules = ImmutableArray.CreateBuilder<RuleModel>();
        var rulesPath = section.PathOf("rules");
        if (section.Get("rules") is not { } rulesNode)
        {
            errors.Add(
                node.At,
                rulesPath,
                $"{rulesPath}: missing. Write a list of rules, the first one that matches wins."
            );
        }
        else if (ReadList(rulesNode, rulesPath, "rules", 1, 1000) is { } items)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (BindRule(items[i], $"{rulesPath}[{i}]", uses) is { } rule)
                {
                    rules.Add(rule);
                }
            }
        }

        return new StyleModel(name, opacity, rules.ToImmutable());
    }

    private RuleModel? BindRule(Node node, string path, List<ColumnUse> uses)
    {
        if (Open(node, path, ["when", "scale", "fill", "stroke", "symbol"]) is not { } section)
        {
            return null;
        }

        RowFilter? when = null;
        if (section.Get("when") is { } whenNode)
        {
            when = BindFilter(whenNode, section.PathOf("when"), uses);
        }

        var from = 0.0;
        var to = double.PositiveInfinity;
        if (section.Get("scale") is { } scaleNode)
        {
            (from, to) = ReadScale(scaleNode, section.PathOf("scale"));
        }

        Rgba? fill = section.Get("fill") is { } fillNode ? ReadColour(fillNode, section.PathOf("fill")) : null;
        Stroke? line = section.Get("stroke") is { } strokeNode
            ? ReadStroke(strokeNode, section.PathOf("stroke"), full: true)
            : null;
        Symbol? symbol = section.Get("symbol") is { } symbolNode
            ? ReadSymbol(symbolNode, section.PathOf("symbol"))
            : null;

        if (
            fill is null
            && line is null
            && symbol is null
            && section.Get("fill") is null
            && section.Get("stroke") is null
            && section.Get("symbol") is null
        )
        {
            errors.Add(
                node.At,
                path,
                $"{path}: the rule draws nothing. Add fill (polygons), stroke (polygons and lines) or symbol (points)."
            );
        }

        return new RuleModel(when, from, to, fill, line, symbol);
    }

    private (double From, double To) ReadScale(Node node, string path)
    {
        var from = 0.0;
        var to = double.PositiveInfinity;
        if (Open(node, path, ["from", "to"]) is not { } section)
        {
            return (from, to);
        }

        if (section.Get("from") is null && section.Get("to") is null)
        {
            errors.Add(
                node.At,
                path,
                $"{path}: empty. Write from, to or both: scale denominators, from included and to excluded."
            );
            return (from, to);
        }

        var fromGiven = false;
        var toGiven = false;
        if (
            section.Get("from") is { } f
            && ReadNumber(f, section.PathOf("from"), 0, false, 1e12, "a scale denominator") is { } fromValue
        )
        {
            from = fromValue;
            fromGiven = true;
        }

        if (
            section.Get("to") is { } t
            && ReadNumber(t, section.PathOf("to"), 0, true, 1e12, "a scale denominator") is { } toValue
        )
        {
            to = toValue;
            toGiven = true;
        }

        if (fromGiven && toGiven && from >= to)
        {
            errors.Add(
                section.Get("from")!.At,
                path,
                $"{path}: from ({from}) is not below to ({to}). The range holds from and excludes to."
            );
        }

        return (from, to);
    }

    private Stroke? ReadStroke(Node node, string path, bool full)
    {
        var keys = full ? new[] { "color", "width", "dash", "casing" } : ["color", "width"];
        if (Open(node, path, keys) is not { } section)
        {
            return null;
        }

        Rgba? color = null;
        if (section.Get("color") is { } colorNode)
        {
            color = ReadColour(colorNode, section.PathOf("color"));
        }
        else
        {
            errors.Add(
                node.At,
                section.PathOf("color"),
                $"{section.PathOf("color")}: missing. Write the colour in quotes, for example color: \"#604020\"."
            );
        }

        var width = ReadWidth(section, "width", 1f);
        var dash = ImmutableArray<float>.Empty;
        if (section.Get("dash") is { } dashNode)
        {
            dash = ReadDash(dashNode, section.PathOf("dash"));
        }

        Rgba? casingColor = null;
        var casingWidth = 0f;
        if (
            section.Get("casing") is { } casingNode
            && Open(casingNode, section.PathOf("casing"), ["color", "width"]) is { } casing
        )
        {
            if (casing.Get("color") is { } casingColorNode)
            {
                casingColor = ReadColour(casingColorNode, casing.PathOf("color"));
            }
            else
            {
                errors.Add(
                    casingNode.At,
                    casing.PathOf("color"),
                    $"{casing.PathOf("color")}: missing. Write the colour in quotes, for example color: \"#808080\"."
                );
            }

            casingWidth = ReadWidth(casing, "width", 1f);
        }

        return color is { } c ? new Stroke(c, width, dash, casingColor, casingColor is null ? 0 : casingWidth) : null;
    }

    private float ReadWidth(Section section, string key, float fallback) =>
        section.Get(key) is { } node
            ? (float)(
                ReadNumber(node, section.PathOf(key), 0, true, MaxPixels, "a width in pixels, for example 1.5")
                ?? fallback
            )
            : fallback;

    private ImmutableArray<float> ReadDash(Node node, string path)
    {
        var items = ReadList(node, path, "pairs of on and off lengths in pixels, for example [4, 3]", 2, 16);
        if (items is null)
        {
            return [];
        }

        if (items.Count % 2 != 0)
        {
            errors.Add(
                node.At,
                path,
                $"{path}: {Display.Count(items.Count, "length", "lengths")}. Write them in pairs of on and off, for example [4, 3]."
            );
            return [];
        }

        var result = ImmutableArray.CreateBuilder<float>();
        for (var i = 0; i < items.Count; i++)
        {
            if (ReadNumber(items[i], $"{path}[{i}]", 0, true, MaxPixels, "a length in pixels") is { } length)
            {
                result.Add((float)length);
            }
        }

        return result.ToImmutable();
    }

    private Symbol? ReadSymbol(Node node, string path)
    {
        if (Open(node, path, ["shape", "size", "fill", "stroke"]) is not { } section)
        {
            return null;
        }

        SymbolShape? shape = null;
        if (section.Get("shape") is { } shapeNode)
        {
            shape = ReadEnum(
                shapeNode,
                section.PathOf("shape"),
                [
                    ("circle", SymbolShape.Circle),
                    ("square", SymbolShape.Square),
                    ("triangle", SymbolShape.Triangle),
                    ("diamond", SymbolShape.Diamond),
                    ("cross", SymbolShape.Cross),
                ]
            );
        }
        else
        {
            errors.Add(
                node.At,
                section.PathOf("shape"),
                $"{section.PathOf("shape")}: missing. Write one of circle, square, triangle, diamond, cross."
            );
        }

        var size = 6f;
        if (section.Get("size") is { } sizeNode)
        {
            size = (float)(
                ReadNumber(sizeNode, section.PathOf("size"), 0, true, MaxPixels, "a size in pixels, for example 8")
                ?? size
            );
        }

        Rgba? fill = section.Get("fill") is { } fillNode ? ReadColour(fillNode, section.PathOf("fill")) : null;
        Stroke? outline = section.Get("stroke") is { } strokeNode
            ? ReadStroke(strokeNode, section.PathOf("stroke"), full: false)
            : null;
        if (section.Get("fill") is null && section.Get("stroke") is null)
        {
            errors.Add(
                node.At,
                path,
                $"{path}: the symbol has neither fill nor stroke, so it is invisible. Add one of them."
            );
        }

        return shape is { } s ? new Symbol(s, size, fill, outline) : null;
    }
}
