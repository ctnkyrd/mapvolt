using Mapvolt.Core;

namespace Mapvolt.Render;

/// <summary>
/// Draws a whole cell, also if only a part of it lies in the picture. Skia draws a shape differently if the surface
/// cuts it at another place, so a cell at the edge is drawn in full beside the picture and its part is copied.
/// </summary>
internal sealed class CellWindow
{
    private byte[]? _whole;

    public void Paint<TState>(Span<byte> pixels, PixelSize size, Cell cell, TState state, PaintAction<TState> action)
        where TState : allows ref struct
    {
        var (x0, y0) = (Math.Max(0, cell.X), Math.Max(0, cell.Y));
        var (x1, y1) = (Math.Min(size.Width, cell.X + cell.Width), Math.Min(size.Height, cell.Y + cell.Height));
        if (x1 - x0 == cell.Width && y1 - y0 == cell.Height)
        {
            SkiaBridge.Paint(pixels, size, cell, state, action);
            return;
        }
        _whole ??= new byte[Cells.Side * Cells.Side * 4];
        var length = (x1 - x0) * 4;
        for (var y = y0; y < y1; y++)
        {
            pixels.Slice((y * size.Width + x0) * 4, length).CopyTo(_whole.AsSpan(At(y)));
        }
        SkiaBridge.Paint(
            _whole,
            new PixelSize(cell.Width, cell.Height),
            new Cell(0, 0, cell.Width, cell.Height),
            state,
            action
        );
        for (var y = y0; y < y1; y++)
        {
            _whole.AsSpan(At(y), length).CopyTo(pixels[((y * size.Width + x0) * 4)..]);
        }

        int At(int y) => ((y - cell.Y) * cell.Width + x0 - cell.X) * 4;
    }
}
