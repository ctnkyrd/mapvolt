using Mapvolt.Core;

namespace Mapvolt.Render;

/// <summary>Draws with Skia on the CPU into the memory of the caller. Holds no state.</summary>
public sealed class SkiaRasterizer : IRasterizer
{
    public ILayerPainter Begin(
        ICpuSlot slot,
        Picture target,
        CompiledStyle style,
        bool polygonsOverlap,
        IMemoryLease memory
    ) => new LayerPainter(target, style, polygonsOverlap, memory);
}

/// <summary>What stays with a CPU slot and serves one layer after the other.</summary>
internal sealed class PainterTools : IDisposable
{
    public SkiaPath Path { get; } = new();

    public Dasher Dasher { get; } = new();

    public LongLine LongLine { get; } = new();

    public CellWindow Window { get; } = new();

    public Cells Cells { get; } = new();

    private const int MostKept = (64 << 10) / sizeof(float);

    private float[] _local = [];

    /// <summary>The points as seen from the corner of a cell. Valid until the next call.</summary>
    public ReadOnlySpan<float> Move(ReadOnlySpan<float> xy, Cell cell)
    {
        if (cell is { X: 0, Y: 0 })
        {
            return xy;
        }
        if (_local.Length < xy.Length)
        {
            _local = new float[Math.Max(xy.Length, Math.Max(512, 2 * _local.Length))];
        }
        for (var i = 0; i + 1 < xy.Length; i += 2)
        {
            _local[i] = xy[i] - cell.X;
            _local[i + 1] = xy[i + 1] - cell.Y;
        }
        return _local.AsSpan(0, xy.Length);
    }

    /// <summary>
    /// After each piece. No budget sees these arrays, so a huge shape must not leave its size behind in the slot.
    /// </summary>
    public void Trim()
    {
        _local = Kept(_local);
        LongLine.Trim();
        Dasher.Trim();
    }

    /// <summary>The array, or an empty one if it has more than 64 KB.</summary>
    public static float[] Kept(float[] array) => array.Length > MostKept ? [] : array;

    public void Dispose() => Path.Dispose();
}
