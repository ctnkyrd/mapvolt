using SkiaSharp;

namespace Mapvolt.Render;

/// <summary>
/// Draws solid lines with very many points. Skia makes an outline of every point it gets, also of those out of
/// sight: a line of a million points with a casing took 400 MB, which no budget sees, and all of it again for each
/// cell. So only the segments near the cell are passed on, and not many more than <see cref="MostPoints"/> at once.
/// </summary>
/// <remarks>
/// Segments are left out, never cut, so what remains lies exactly where it was. Where a path ends because it is full,
/// the next one repeats the last segment, so the corner between them is drawn. Only there a translucent line is
/// mixed twice.
/// </remarks>
internal sealed class LongLine
{
    /// <summary>Shorter features go to Skia as they are.</summary>
    public const int From = 1024;

    /// <summary>[estimate] Some 25 MB in Skia for a wide line with round corners.</summary>
    public const int MostPoints = 1 << 14;

    private float[] _joined = [];
    private int _inPath;

    /// <summary>Before the first line of a feature. After the last one the caller draws the path.</summary>
    public void Begin(SkiaPath path)
    {
        path.Clear();
        _inPath = 0;
    }

    public void Trim() => _joined = PainterTools.Kept(_joined);

    /// <param name="xy">The points.</param>
    /// <param name="isRing">The end is a corner like any other.</param>
    /// <param name="visible">The cell, wider by half the line and a little more.</param>
    /// <param name="target">Where to draw.</param>
    public void Add(ReadOnlySpan<float> xy, bool isRing, SKRect visible, in Dasher.Target target)
    {
        if (isRing && xy.Length >= 2 && (xy[0] != xy[^2] || xy[1] != xy[^1]))
        {
            xy = (float[])[.. xy, xy[0], xy[1]]; // the sources close every ring, so this is rare
        }
        var segments = xy.Length / 2 - 1;
        var opening = 0; // segments of the first run of a ring, which is joined to the last run
        var first = -1; // of the run of visible segments
        for (var i = 0; i < segments; i++)
        {
            var isNear = IsNear(xy.Slice(2 * i, 4), visible);
            if (first >= 0 && (!isNear || i - first >= MostPoints))
            {
                if (isRing && first == 0)
                {
                    opening = i;
                }
                else
                {
                    Put(xy[(2 * first)..(2 * i + 2)], false, target);
                }
                first = isNear ? i - 1 : -1;
            }
            else if (first < 0 && isNear)
            {
                first = i;
            }
        }
        if (first == 0)
        {
            Put(isRing ? xy[..^2] : xy, isRing, target); // all of it
        }
        else if (first > 0 && opening > 0)
        {
            var last = xy[(2 * first)..];
            var start = xy[2..(2 * opening + 2)];
            if (_joined.Length < last.Length + start.Length)
            {
                _joined = new float[last.Length + start.Length];
            }
            last.CopyTo(_joined);
            start.CopyTo(_joined.AsSpan(last.Length));
            Put(_joined.AsSpan(0, last.Length + start.Length), false, target);
        }
        else if (first > 0)
        {
            Put(xy[(2 * first)..], false, target);
        }
        else if (opening > 0)
        {
            Put(xy[..(2 * opening + 2)], false, target);
        }
    }

    private void Put(ReadOnlySpan<float> xy, bool closed, in Dasher.Target target)
    {
        target.Path.Add(xy, closed);
        _inPath += xy.Length / 2;
        if (_inPath >= MostPoints)
        {
            target.Ct.ThrowIfCancellationRequested();
            target.Path.Draw(target.Canvas, target.Paint);
            Begin(target.Path);
        }
    }

    /// <summary>Whether the box of a segment touches the visible box. Says yes too often, never too rarely.</summary>
    private static bool IsNear(ReadOnlySpan<float> segment, SKRect visible) =>
        Math.Max(segment[0], segment[2]) >= visible.Left
        && Math.Min(segment[0], segment[2]) <= visible.Right
        && Math.Max(segment[1], segment[3]) >= visible.Top
        && Math.Min(segment[1], segment[3]) <= visible.Bottom;
}
