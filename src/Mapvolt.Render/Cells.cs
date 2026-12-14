using Mapvolt.Core;

namespace Mapvolt.Render;

/// <summary>A rectangle of whole pixels in a picture.</summary>
internal readonly record struct Cell(int X, int Y, int Width, int Height);

/// <summary>
/// Sorts the items of one piece into cells of 256 x 256 pixels. Every cell is drawn like a picture of its own.
/// </summary>
/// <remarks>
/// Why: Skia cuts a shape at the edge of the surface and moves the cut to a quarter of a pixel. The same road then
/// looked different in a tile and in a large picture, by up to 70 of 255 along its whole length. The cells lie on a
/// grid counted from the origin of the CRS, as web map tiles do, so every picture cuts a shape at the same places.
/// A cell at the edge of a picture reaches beyond it.
/// </remarks>
internal sealed class Cells
{
    public const int Side = 256;

    private readonly record struct Range(int X0, int Y0, int X1, int Y1);

    private Range[] _ranges = new Range[1024];
    private int[] _first = new int[2]; // per cell, position of its first item in _items
    private int[] _items = new int[1024];
    private PixelSize _size; // from the corner of the first cell
    private int _left;
    private int _top;
    private int _count;

    public int Columns => (_size.Width + Side - 1) / Side;

    public int Count => Columns * ((_size.Height + Side - 1) / Side);

    /// <summary>The numbers of the items that touch a cell, in the order in which they were added.</summary>
    public ReadOnlySpan<int> ItemsOf(int cell) => _items.AsSpan(_first[cell].._first[cell + 1]);

    public Cell this[int cell]
    {
        get
        {
            var (x, y) = (cell % Columns * Side, cell / Columns * Side);
            return new Cell(x - _left, y - _top, Side, Side);
        }
    }

    public void Begin(Picture picture, int items)
    {
        (_left, _top) = (InCell(picture.GridX), InCell(picture.GridY));
        _size = new PixelSize(_left + picture.Size.Width, _top + picture.Size.Height);
        _count = 0;
        if (_ranges.Length < items)
        {
            _ranges = new Range[items];
        }
        if (_first.Length < Count + 2)
        {
            _first = new int[Count + 2];
        }
        Array.Clear(_first);
    }

    /// <summary>Where a pixel lies in its cell. Pixels west and north of the origin have negative numbers.</summary>
    private static int InCell(long pixel) => (int)((pixel % Side + Side) % Side);

    /// <summary>The next item. Its box is <paramref name="reach"/> wider on each side; NaN touches nothing.</summary>
    public void Add(in ShapeMeasure box, float reach)
    {
        var (minX, maxX) = (box.MinX + _left - reach, box.MaxX + _left + reach);
        var (minY, maxY) = (box.MinY + _top - reach, box.MaxY + _top + reach);
        if (!(maxX >= _left && maxY >= _top && minX < _size.Width && minY < _size.Height))
        {
            Skip();
            return;
        }
        var range = new Range(
            (int)Math.Max(_left, minX) / Side,
            (int)Math.Max(_top, minY) / Side,
            (int)Math.Min(_size.Width - 1, maxX) / Side,
            (int)Math.Min(_size.Height - 1, maxY) / Side
        );
        _ranges[_count++] = range;
        for (var y = range.Y0; y <= range.Y1; y++)
        {
            for (var x = range.X0; x <= range.X1; x++)
            {
                _first[y * Columns + x + 2]++; // two ahead: End moves the sums into place
            }
        }
    }

    /// <summary>The next item is not drawn.</summary>
    public void Skip() => _ranges[_count++] = new Range(0, 0, -1, -1);

    public void End()
    {
        for (var cell = 2; cell < Count + 2; cell++)
        {
            _first[cell] += _first[cell - 1];
        }
        var total = _first[Count + 1];
        if (_items.Length < total)
        {
            _items = new int[Math.Max(total, 2 * _items.Length)];
        }
        for (var item = 0; item < _count; item++)
        {
            var range = _ranges[item];
            for (var y = range.Y0; y <= range.Y1; y++)
            {
                for (var x = range.X0; x <= range.X1; x++)
                {
                    _items[_first[y * Columns + x + 1]++] = item;
                }
            }
        }
    }
}
