using System.Runtime.InteropServices;
using Mapvolt.Core;
using SkiaSharp;

namespace Mapvolt.Render;

/// <summary>Draws one layer. Paints belong to the layer, the path and all buffers to the slot.</summary>
internal sealed class LayerPainter : ILayerPainter
{
    /// <summary>A polygon smaller than this in both directions is stamped: after thinning it may have no area left.</summary>
    private const float Tiny = 1.5f;

    /// <summary>
    /// [estimate] The least ink of a tiny shape, in parts of one pixel: 8 of 255 levels. Less would be lost by rounding,
    /// and a thousand tiny buildings would leave an empty map.
    /// </summary>
    private const float LeastInk = 1 / 32f;

    private readonly Picture _target;
    private readonly RulePaints?[] _paints;
    private readonly CompiledStyle _style;
    private readonly INativeBlock? _layer; // null: draws straight into the picture
    private readonly SKPaint _stamp;
    private bool _disposed;

    public LayerPainter(Picture target, CompiledStyle style, bool polygonsOverlap, IMemoryLease memory)
    {
        _target = target;
        _style = style;
        _paints = new RulePaints?[style.Rules.Length];

        // Neighbours that each cover half a pixel add up to a full one only in an empty layer, and only if nothing
        // else lies in it. With a line the seam is below the line anyway.
        var addsUp = !polygonsOverlap && style.Rules.All(rule => rule.Line is null && rule.Symbol is null);
        if (addsUp || style.Opacity < 1)
        {
            _layer = memory.Rent(target.Pixels.Length);
            _layer.Span.Clear();
        }
        _stamp = new SKPaint { IsAntialias = true, BlendMode = addsUp ? SKBlendMode.Plus : SKBlendMode.SrcOver };
    }

    public void Draw(
        ICpuSlot slot,
        IReadOnlyList<PixelBatch> batches,
        ReadOnlySpan<DrawItem> piece,
        DrawPass pass,
        CancellationToken ct
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tools = slot.State(static () => new PainterTools());
        var cells = tools.Cells;
        cells.Begin(_target, piece.Length);
        foreach (ref readonly var item in piece)
        {
            Sort(cells, batches[item.Batch], item, pass);
        }
        cells.End();

        var pixels = _layer is null ? _target.Pixels : _layer.Span;
        try
        {
            for (var i = 0; i < cells.Count; i++)
            {
                var items = cells.ItemsOf(i);
                if (!items.IsEmpty)
                {
                    var work = new Work(this, tools, cells[i], batches, piece, items, pass, ct);
                    tools.Window.Paint(pixels, _target.Size, cells[i], work, static (canvas, w) =>
                        w.Painter.Draw(canvas, w)
                    );
                }
            }
        }
        finally
        {
            tools.Trim();
        }
    }

    /// <summary>Puts the layer into the picture and returns its block.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_layer is not null)
        {
            var opacity = (uint)MathF.Round(Math.Clamp(_style.Opacity, 0, 1) * 255);
            Blending.Over(
                MemoryMarshal.Cast<byte, uint>(_layer.Span),
                MemoryMarshal.Cast<byte, uint>(_target.Pixels),
                opacity
            );
            _layer.Dispose();
        }
        foreach (var paints in _paints)
        {
            paints?.Dispose();
        }
        _stamp.Dispose();
    }

    private readonly ref struct Work(
        LayerPainter painter,
        PainterTools tools,
        Cell cell,
        IReadOnlyList<PixelBatch> batches,
        ReadOnlySpan<DrawItem> piece,
        ReadOnlySpan<int> items,
        DrawPass pass,
        CancellationToken ct
    )
    {
        public LayerPainter Painter { get; } = painter;
        public PainterTools Tools { get; } = tools;
        public Cell Cell { get; } = cell;
        public IReadOnlyList<PixelBatch> Batches { get; } = batches;
        public ReadOnlySpan<DrawItem> Piece { get; } = piece;
        public ReadOnlySpan<int> Items { get; } = items;
        public DrawPass Pass { get; } = pass;
        public CancellationToken Ct { get; } = ct;
    }

    private RulePaints PaintsOf(int rule) => _paints[rule] ??= new RulePaints(_style.Rules[rule], _stamp.BlendMode);

    /// <summary>Finds the cells that an item touches in this pass. One pixel more, for the smooth edge.</summary>
    private void Sort(Cells cells, PixelBatch batch, in DrawItem item, DrawPass pass)
    {
        var (fill, line) = PaintsOf(item.Rule).For(batch.Kinds[item.Feature], pass);
        if (fill is null && line is null)
        {
            cells.Skip();
            return;
        }
        var reach = (line?.StrokeWidth ?? 0) / 2 + 1;
        if (batch.Kinds[item.Feature] != GeometryKind.Point)
        {
            cells.Add(batch.Measures[item.Feature], reach);
            return;
        }
        var (x0, y0, x1, y1) = (float.MaxValue, float.MaxValue, float.MinValue, float.MinValue);
        var (first, last) = Lines(batch, item.Feature);
        for (var i = first; i < last; i++)
        {
            var xy = Points(batch, i);
            for (var p = 0; p + 1 < xy.Length; p += 2)
            {
                (x0, x1) = (Math.Min(x0, xy[p]), Math.Max(x1, xy[p]));
                (y0, y1) = (Math.Min(y0, xy[p + 1]), Math.Max(y1, xy[p + 1]));
            }
        }
        cells.Add(new ShapeMeasure(x0, y0, x1, y1, 0, 0), reach + _style.Rules[item.Rule].Symbol!.Size);
    }

    private void Draw(SKCanvas canvas, Work work)
    {
        foreach (var i in work.Items)
        {
            work.Ct.ThrowIfCancellationRequested();
            ref readonly var item = ref work.Piece[i];
            var batch = work.Batches[item.Batch];
            var kind = batch.Kinds[item.Feature];
            var (fill, line) = PaintsOf(item.Rule).For(kind, work.Pass);
            if (kind == GeometryKind.Point)
            {
                DrawPoints(canvas, work, batch, item, fill, line);
            }
            else if (kind == GeometryKind.Polygon && IsTiny(batch.Measures[item.Feature]))
            {
                DrawTiny(canvas, work, batch.Measures[item.Feature], _style.Rules[item.Rule], fill, line);
            }
            else
            {
                DrawShape(canvas, work, batch, item, kind == GeometryKind.Polygon, fill, line);
            }
        }
    }

    private void DrawShape(
        SKCanvas canvas,
        in Work work,
        PixelBatch batch,
        in DrawItem item,
        bool isPolygon,
        SKPaint? fill,
        SKPaint? line
    )
    {
        var path = work.Tools.Path;
        var dash = work.Pass == DrawPass.Main ? PaintsOf(item.Rule).LineDash : null;
        var (first, last) = Lines(batch, item.Feature);
        var isLong = line is not null && dash is null && IsLong(batch, first, last);
        var reach = isPolygon ? 0 : (line?.StrokeWidth ?? 0) / 2;
        var isAtSide = last - first == 1 && CrossesSide(batch.Measures[item.Feature], work.Cell, reach);
        if (isAtSide && isPolygon && fill is not null)
        {
            FillInTwoPieces(canvas, path, work.Tools.Move(Points(batch, first), work.Cell), fill);
            fill = null;
        }
        if (fill is not null || (line is not null && dash is null && !isLong))
        {
            path.Clear();
            for (var i = first; i < last; i++)
            {
                var xy = work.Tools.Move(Points(batch, i), work.Cell);
                // A line that returns to its start, such as a roundabout, gets a corner there and not two ends.
                path.Add(xy, isPolygon || IsClosed(xy));
                if (isAtSide && !isPolygon && IsThinAndStraight(xy, line))
                {
                    path.Add(xy, closed: false); // see FillInTwoPieces; in one path both are painted once
                }
            }
            if (fill is not null)
            {
                path.Draw(canvas, fill);
            }
            if (line is not null && dash is null && !isLong)
            {
                path.Draw(canvas, line);
            }
        }
        if (line is null || (dash is null && !isLong))
        {
            return;
        }
        var target = new Dasher.Target(path, canvas, line, work.Ct);
        var margin = line.StrokeWidth / 2 + 2;
        var visible = new SKRect(-margin, -margin, work.Cell.Width + margin, work.Cell.Height + margin);
        if (dash is null)
        {
            work.Tools.LongLine.Begin(path);
            for (var i = first; i < last; i++)
            {
                var xy = work.Tools.Move(Points(batch, i), work.Cell);
                work.Tools.LongLine.Add(xy, isPolygon || IsClosed(xy), visible, target);
            }
        }
        else
        {
            var dasher = work.Tools.Dasher;
            dasher.Begin(path);
            for (var i = first; i < last; i++)
            {
                dasher.Add(work.Tools.Move(Points(batch, i), work.Cell), isPolygon, dash, visible, target);
            }
        }
        path.Draw(canvas, line);
    }

    /// <summary>Fills a ring that crosses the left or right side of its cell.</summary>
    /// <remarks>
    /// Why: Skia fills a convex shape in a way of its own. Where the side of the surface cuts a nearly level edge, that
    /// way goes on at the next full row, and the edge loses most of a pixel along its whole length in the cell. A
    /// shape of two pieces is not convex for Skia and is filled in the general way, which has no such fault. That
    /// costs about a quarter more fill time ([measured] on arm64), so only shapes at a side get a second piece: one
    /// point without area. An outline must not get it. Its round corners would show a dot there, up to 90 of 255
    /// levels darker. LevelEdgeTests fails if Skia changes this.
    /// </remarks>
    private static void FillInTwoPieces(SKCanvas canvas, SkiaPath path, ReadOnlySpan<float> ring, SKPaint fill)
    {
        if (ring.IsEmpty)
        {
            return;
        }
        path.Clear();
        path.Add(ring, closed: true);
        path.Add(ring[..2], closed: true);
        path.Draw(canvas, fill);
    }

    /// <summary>
    /// The outline of such a line is convex as well. Up to a width of 1 Skia has no outline and would mix a second line
    /// with the first; there the fault does not occur. Round ends make another shape, for which a second line does
    /// not help.
    /// </summary>
    private static bool IsThinAndStraight(ReadOnlySpan<float> xy, SKPaint? line) =>
        xy.Length == 4 && line is { StrokeWidth: > 1 and < RulePaints.RoundFrom };

    private static bool CrossesSide(in ShapeMeasure box, Cell cell, float reach) =>
        box.MinX - reach < cell.X || box.MaxX + reach > cell.X + cell.Width;

    private static bool IsClosed(ReadOnlySpan<float> xy) => xy.Length >= 8 && xy[0] == xy[^2] && xy[1] == xy[^1];

    private static bool IsLong(PixelBatch batch, int first, int last) =>
        batch.FirstVertex[last] - batch.FirstVertex[first] > LongLine.From;

    private void DrawPoints(
        SKCanvas canvas,
        in Work work,
        PixelBatch batch,
        in DrawItem item,
        SKPaint? fill,
        SKPaint? line
    )
    {
        var symbol = _style.Rules[item.Rule].Symbol!;
        var reach = symbol.Size + (line?.StrokeWidth ?? 0) + 1;
        var (first, last) = Lines(batch, item.Feature);
        for (var i = first; i < last; i++)
        {
            var xy = work.Tools.Move(Points(batch, i), work.Cell);
            for (var p = 0; p + 1 < xy.Length; p += 2)
            {
                var (x, y) = (xy[p], xy[p + 1]);
                if (x >= -reach && y >= -reach && x <= work.Cell.Width + reach && y <= work.Cell.Height + reach)
                {
                    work.Ct.ThrowIfCancellationRequested(); // a feature may have a million points
                    Symbols.Draw(canvas, work.Tools.Path, symbol, x, y, fill, line);
                }
            }
        }
    }

    private static bool IsTiny(in ShapeMeasure box) => box.MaxX - box.MinX < Tiny && box.MaxY - box.MinY < Tiny;

    private void DrawTiny(
        SKCanvas canvas,
        in Work work,
        in ShapeMeasure box,
        CompiledRule rule,
        SKPaint? fill,
        SKPaint? line
    )
    {
        if (fill is not null)
        {
            Stamp(canvas, work.Cell, box, 0, MathF.Abs(box.Area), rule.Fill!.Value);
        }
        if (line is not null)
        {
            var (width, height, stroke) = (box.MaxX - box.MinX, box.MaxY - box.MinY, line.StrokeWidth);
            var hole = Math.Max(0, width - stroke) * Math.Max(0, height - stroke);
            var color = work.Pass == DrawPass.Main ? rule.Line!.Color : rule.Line!.CasingColor!.Value;
            Stamp(canvas, work.Cell, box, stroke / 2, (width + stroke) * (height + stroke) - hole, color);
        }
    }

    /// <summary>
    /// Spreads <paramref name="ink"/> square pixels of colour over the box of a tiny shape, which is
    /// <paramref name="half"/> wider on each side. Very little ink goes into one pixel.
    /// </summary>
    private void Stamp(SKCanvas canvas, Cell cell, in ShapeMeasure box, float half, float ink, Rgba color)
    {
        var x = (box.MinX + box.MaxX) / 2 - cell.X;
        var y = (box.MinY + box.MaxY) / 2 - cell.Y;
        var width = Math.Max(box.MaxX - box.MinX + 2 * half, 0.25f);
        var height = Math.Max(box.MaxY - box.MinY + 2 * half, 0.25f);
        if (!(ink >= LeastInk))
        {
            (x, y, width, height, ink) = (MathF.Floor(x) + 0.5f, MathF.Floor(y) + 0.5f, 1, 1, LeastInk);
        }
        var alpha = color.A * Math.Min(1, ink / (width * height));
        _stamp.Color = new SKColor(color.R, color.G, color.B, (byte)Math.Clamp(MathF.Round(alpha), 1, 255));
        canvas.DrawRect(x - width / 2, y - height / 2, width, height, _stamp);
    }

    /// <summary>The rings, lines or groups of points of a feature, over all its parts.</summary>
    private static (int First, int Last) Lines(PixelBatch batch, int feature)
    {
        var parts = batch.FirstPart;
        var rings = batch.FirstRing;
        return (rings[parts[feature]], rings[parts[feature + 1]]);
    }

    private static ReadOnlySpan<float> Points(PixelBatch batch, int ring)
    {
        var vertices = batch.FirstVertex;
        return batch.Xy[(2 * vertices[ring])..(2 * vertices[ring + 1])];
    }
}
