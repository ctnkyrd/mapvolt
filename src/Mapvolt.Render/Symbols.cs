using Mapvolt.Core;
using SkiaSharp;

namespace Mapvolt.Render;

/// <summary>The five symbols. Each fits into a square of its size around the point.</summary>
internal static class Symbols
{
    public static void Draw(
        SKCanvas canvas,
        SkiaPath path,
        Symbol symbol,
        float x,
        float y,
        SKPaint? fill,
        SKPaint? line
    )
    {
        var r = symbol.Size / 2;
        if (symbol.Shape == SymbolShape.Circle)
        {
            if (fill is not null)
            {
                canvas.DrawCircle(x, y, r, fill);
            }
            if (line is not null)
            {
                canvas.DrawCircle(x, y, r, line);
            }
            return;
        }

        path.Clear();
        var a = r / 4; // half the width of an arm: a cross is four arms wide
        switch (symbol.Shape)
        {
            case SymbolShape.Square:
                path.Add([x - r, y - r, x + r, y - r, x + r, y + r, x - r, y + r], closed: true);
                break;
            case SymbolShape.Triangle:
                path.Add([x, y - r, x + r, y + r, x - r, y + r], closed: true);
                break;
            case SymbolShape.Diamond:
                path.Add([x, y - r, x + r, y, x, y + r, x - r, y], closed: true);
                break;
            case SymbolShape.Cross:
                path.Add(
                    [
                        x - a,
                        y - r,
                        x + a,
                        y - r,
                        x + a,
                        y - a,
                        x + r,
                        y - a,
                        x + r,
                        y + a,
                        x + a,
                        y + a,
                        x + a,
                        y + r,
                        x - a,
                        y + r,
                        x - a,
                        y + a,
                        x - r,
                        y + a,
                        x - r,
                        y - a,
                        x - a,
                        y - a,
                    ],
                    closed: true
                );
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(symbol), symbol.Shape, "Unknown symbol.");
        }
        if (fill is not null)
        {
            path.Draw(canvas, fill);
        }
        if (line is not null)
        {
            path.Draw(canvas, line);
        }
    }
}
