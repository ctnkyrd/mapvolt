using System.Collections.Immutable;

namespace Mapvolt.Core;

// ---- drawing ----
public sealed record Stroke(Rgba Color, float Width, ImmutableArray<float> Dash, Rgba? CasingColor, float CasingWidth);

public enum SymbolShape
{
    Circle,
    Square,
    Triangle,
    Diamond,
    Cross,
}

public sealed record Symbol(SymbolShape Shape, float Size, Rgba? Fill, Stroke? Outline);

public sealed record CompiledRule(
    int Condition, // bit number, -1: always true
    double FromScale,
    double ToScale,
    Rgba? Fill,
    Stroke? Line,
    Symbol? Symbol
);

public sealed record CompiledStyle(string Name, float Opacity, ImmutableArray<CompiledRule> Rules);

public enum DrawPass
{
    Casing,
    Main,
}

/// <summary>RGBA with premultiplied alpha. Owned by the request.</summary>
public abstract class Picture : IDisposable
{
    public required PixelSize Size { get; init; }

    /// <summary>
    /// Position of the top left pixel in whole pixels, east (X) and south (Y) of the origin of the CRS, rounded to
    /// the nearest pixel.
    /// </summary>
    public required long GridX { get; init; }

    /// <inheritdoc cref="GridX"/>
    public required long GridY { get; init; }

    public abstract Span<byte> Pixels { get; }
    public abstract void Dispose();
}

public interface IRasterizer
{
    ILayerPainter Begin(ICpuSlot slot, Picture target, CompiledStyle style, bool polygonsOverlap, IMemoryLease memory);
}

/// <summary>Dispose writes the layer into the picture.</summary>
public interface ILayerPainter : IDisposable
{
    /// <summary>
    /// Consecutive pieces of at most 1,024 sorted items, first all for Casing, then all for Main.
    /// Between two pieces the slot may change and the request may end. Draw itself also ends when
    /// <paramref name="ct"/> is cancelled. After a cancelled Draw only Dispose is allowed, and the picture must not
    /// be used.
    /// </summary>
    void Draw(
        ICpuSlot slot,
        IReadOnlyList<PixelBatch> batches,
        ReadOnlySpan<DrawItem> piece,
        DrawPass pass,
        CancellationToken ct
    );
}
