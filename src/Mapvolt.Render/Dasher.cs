using System.Collections.Immutable;
using SkiaSharp;

namespace Mapvolt.Render;

/// <summary>Lengths of dashes and gaps in pixels, in pairs.</summary>
internal sealed class DashPattern
{
    private DashPattern(float[] lengths)
    {
        Lengths = lengths;
        Ends = new double[lengths.Length];
        foreach (var (i, length) in lengths.Index())
        {
            Total += length;
            Ends[i] = Total;
        }
    }

    public float[] Lengths { get; }

    /// <summary>Where each dash and each gap ends, from the start of the pattern.</summary>
    public double[] Ends { get; }

    public double Total { get; }

    /// <summary>
    /// Null: a solid line. So is a pattern with less than a pixel for each pair, which nobody could see. This
    /// limits the number of dashes to one per pixel of the line, whatever the configuration says.
    /// </summary>
    public static DashPattern? Of(ImmutableArray<float> dash)
    {
        if (dash.IsDefaultOrEmpty || dash.Length % 2 != 0 || dash.Any(length => !(length >= 0)))
        {
            return null;
        }
        var pattern = new DashPattern([.. dash]);
        return pattern.Total >= dash.Length / 2 && double.IsFinite(pattern.Total) ? pattern : null;
    }
}

/// <summary>
/// Cuts a line into dashes. The pattern starts at the first point of the line, however far outside the picture that
/// is, so it continues across tile edges. Only dashes in sight are made: a line of 1,000 km at street scale would
/// have a million of them.
/// </summary>
/// <remarks>
/// Why this always ends: each segment is cut to the visible box first. What lies before the box only decides where in
/// the pattern the visible part begins, by remainder. The visible part is never longer than the diagonal of the box,
/// and the position of each dash is computed from a counter, so it grows by at least one pixel per round of the
/// pattern. A sum of small steps on a large distance would stand still: 1e16 + 1 is 1e16.
/// </remarks>
internal sealed class Dasher
{
    /// <summary>
    /// [estimate] A path with more points is drawn and begun again. It limits the native memory of Skia, which no
    /// budget sees. A translucent line that crosses itself is then mixed twice at the crossing, as two lines would be.
    /// </summary>
    public const int MostPoints = 1 << 14;

    /// <summary>Where the dashes go.</summary>
    public readonly record struct Target(SkiaPath Path, SKCanvas Canvas, SKPaint Paint, CancellationToken Ct);

    private float[] _piece = [];
    private int _length;
    private int _inPath;

    /// <summary>Points given to Skia since the start, for tests.</summary>
    public long Points { get; private set; }

    /// <summary>Before the first line of a feature. After the last one the caller draws the path.</summary>
    public void Begin(SkiaPath path)
    {
        path.Clear();
        _inPath = 0;
    }

    public void Trim() => _piece = PainterTools.Kept(_piece);

    public void Add(ReadOnlySpan<float> xy, bool isRing, DashPattern dash, SKRect visible, in Target target)
    {
        var count = xy.Length / 2;
        if (count < 2)
        {
            return;
        }
        _length = 0;
        var diagonal = double.Hypot(visible.Width, visible.Height);
        var phase = 0.0; // where in the pattern the segment begins
        var segments = isRing && (xy[0] != xy[^2] || xy[1] != xy[^1]) ? count : count - 1;
        for (var i = 0; i < segments; i++)
        {
            var next = i + 1 < count ? i + 1 : 0;
            double ax = xy[2 * i];
            double ay = xy[2 * i + 1];
            var dx = xy[2 * next] - ax;
            var dy = xy[2 * next + 1] - ay;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length == 0)
            {
                continue;
            }
            if (!double.IsFinite(length))
            {
                End(target);
                continue;
            }
            var (from, to) = (0.0, 1.0);
            if (
                Cut(-dx, ax - visible.Left, ref from, ref to)
                && Cut(dx, visible.Right - ax, ref from, ref to)
                && Cut(-dy, ay - visible.Top, ref from, ref to)
                && Cut(dy, visible.Bottom - ay, ref from, ref to)
            )
            {
                if (from > 0)
                {
                    End(target);
                }
                var begin = (phase + from * length % dash.Total) % dash.Total;
                // Far away the fractions are too coarse for a pixel, so the box has the last word.
                var inSight = Math.Min((to - from) * length, diagonal);
                Segment(ax + dx * from, ay + dy * from, dx / length, dy / length, inSight, begin, dash, target);
                if (to < 1)
                {
                    End(target);
                }
            }
            else
            {
                End(target);
            }
            phase = (phase + length % dash.Total) % dash.Total;
        }
        End(target);
    }

    /// <summary>The visible part of a segment: from a point in a direction, beginning inside the pattern.</summary>
    private void Segment(
        double x,
        double y,
        double ux,
        double uy,
        double length,
        double phase,
        DashPattern dash,
        in Target target
    )
    {
        var ends = dash.Ends;
        for (var round = 0; ; round++)
        {
            var start = round * dash.Total - phase;
            for (var i = 0; i < ends.Length; i += 2)
            {
                var from = start + (i == 0 ? 0 : ends[i - 1]);
                var to = start + ends[i];
                if (to <= 0)
                {
                    continue;
                }
                if (from > 0)
                {
                    End(target); // a gap lies before this dash
                }
                if (from >= length)
                {
                    return;
                }
                if (_length == 0)
                {
                    from = Math.Max(0, from);
                    Point(x + ux * from, y + uy * from);
                }
                var last = Math.Min(to, length);
                Point(x + ux * last, y + uy * last);
                if (to > length)
                {
                    return; // the rest of this dash lies on the next segment
                }
                End(target);
            }
        }
    }

    private void Point(double x, double y)
    {
        if (_length + 2 > _piece.Length)
        {
            Array.Resize(ref _piece, Math.Max(256, _piece.Length * 2));
        }
        _piece[_length++] = (float)x;
        _piece[_length++] = (float)y;
    }

    private void End(in Target target)
    {
        if (_length >= 4)
        {
            target.Path.Add(_piece.AsSpan(0, _length), closed: false);
            Points += _length / 2;
            _inPath += _length / 2;
            if (_inPath >= MostPoints)
            {
                target.Ct.ThrowIfCancellationRequested();
                target.Path.Draw(target.Canvas, target.Paint);
                Begin(target.Path);
            }
        }
        _length = 0;
    }

    /// <summary>One side of the box against the line (Liang and Barsky). False: nothing is left.</summary>
    private static bool Cut(double direction, double room, ref double from, ref double to)
    {
        if (direction == 0)
        {
            return room >= 0;
        }
        var t = room / direction;
        if (direction < 0)
        {
            from = Math.Max(from, t);
        }
        else
        {
            to = Math.Min(to, t);
        }
        return from < to;
    }
}
