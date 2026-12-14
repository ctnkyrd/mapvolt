using Mapvolt.Core;
using SkiaSharp;

namespace Mapvolt.Render;

/// <summary>The paints of one rule.</summary>
internal sealed class RulePaints : IDisposable
{
    /// <summary>From this width on joins and ends are round. Below nobody sees it, and it costs half of the time.</summary>
    private const float RoundFrom = 3;

    public RulePaints(CompiledRule rule, SKBlendMode fillMode)
    {
        if (rule.Fill is { } fill)
        {
            Fill = Filled(fill);
            Fill.BlendMode = fillMode;
        }
        (Line, Casing) = Stroked(rule.Line);
        LineDash = rule.Line is { } line ? DashPattern.Of(line.Dash) : null;
        if (Line is not null && LineDash is not null)
        {
            Line.StrokeCap = SKStrokeCap.Butt; // round ends would close the gaps
        }
        if (rule.Symbol is { } symbol)
        {
            SymbolFill = symbol.Fill is { } color ? Filled(color) : null;
            (SymbolLine, SymbolCasing) = Stroked(symbol.Outline);
            if (SymbolLine is not null && DashPattern.Of(symbol.Outline!.Dash) is { } dash)
            {
                SymbolLine.StrokeCap = SKStrokeCap.Butt;
                SymbolLine.PathEffect = SKPathEffect.CreateDash(dash.Lengths, 0);
            }
        }
    }

    public SKPaint? Fill { get; }
    public SKPaint? Line { get; }
    public DashPattern? LineDash { get; }

    /// <summary>The line and its casing in one width. Never dashed: the gaps of a dashed line show it.</summary>
    public SKPaint? Casing { get; }
    public SKPaint? SymbolFill { get; }
    public SKPaint? SymbolLine { get; }
    public SKPaint? SymbolCasing { get; }

    /// <summary>What this rule draws for a kind of geometry: fill to polygons, line to both, symbol to points.</summary>
    public (SKPaint? Fill, SKPaint? Line) For(GeometryKind kind, DrawPass pass) =>
        (kind, pass) switch
        {
            (GeometryKind.Polygon, DrawPass.Main) => (Fill, Line),
            (GeometryKind.Polygon or GeometryKind.Line, DrawPass.Casing) => (null, Casing),
            (GeometryKind.Line, DrawPass.Main) => (null, Line),
            (GeometryKind.Point, DrawPass.Main) => (SymbolFill, SymbolLine),
            (GeometryKind.Point, DrawPass.Casing) => (null, SymbolCasing),
            _ => (null, null),
        };

    public void Dispose()
    {
        Fill?.Dispose();
        Line?.Dispose();
        Casing?.Dispose();
        SymbolFill?.Dispose();
        SymbolLine?.PathEffect?.Dispose();
        SymbolLine?.Dispose();
        SymbolCasing?.Dispose();
    }

    private static SKColor Color(Rgba color) => new(color.R, color.G, color.B, color.A);

    private static SKPaint Filled(Rgba color) => new() { IsAntialias = true, Color = Color(color) };

    private static (SKPaint? Line, SKPaint? Casing) Stroked(Stroke? stroke)
    {
        if (stroke is null || !(stroke.Width > 0))
        {
            return (null, null); // Skia would draw a line of width 0 as a hairline
        }
        var casing = stroke is { CasingColor: { } color, CasingWidth: > 0 }
            ? Stroked(color, stroke.Width + 2 * stroke.CasingWidth)
            : null;
        return (Stroked(stroke.Color, stroke.Width), casing);
    }

    private static SKPaint Stroked(Rgba color, float width) =>
        new()
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            Color = Color(color),
            StrokeWidth = width,
            StrokeJoin = width >= RoundFrom ? SKStrokeJoin.Round : SKStrokeJoin.Bevel,
            StrokeCap = width >= RoundFrom ? SKStrokeCap.Round : SKStrokeCap.Butt,
        };
}
