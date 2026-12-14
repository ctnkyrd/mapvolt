using System.Runtime.InteropServices;
using Mapvolt.Core;
using SkiaSharp;

namespace Mapvolt.Render;

/// <summary>Draws on a canvas that exists only during the call.</summary>
internal delegate void PaintAction<TState>(SKCanvas canvas, TState state)
    where TState : allows ref struct;

/// <summary>
/// Lets Skia draw into memory that we own. Together with <see cref="SkiaPath"/> the only place in this
/// module with <c>unsafe</c>.
/// </summary>
/// <remarks>
/// Why this is safe: the length of the span is compared with width x height x 4 before Skia sees the
/// address, and the region must lie inside the picture. Skia writes only rows of the region: they start at
/// the address plus (y x width + x) x 4, and the distance between rows is that of the whole picture, so their
/// last byte is at most the last byte of the span. The span is pinned for the whole call, and the surface that
/// knows the address is disposed before the pin ends. Skia does not own the memory and never frees it. The
/// canvas belongs to the surface: used after the call, its handle is zero and <see cref="SkiaPath"/> refuses it.
/// </remarks>
internal static unsafe class SkiaBridge
{
    /// <summary>Larger pictures are refused long before. The limit keeps all sizes below within an int.</summary>
    public const int LargestSide = 16_384;

    /// <summary>
    /// The pixels are RGBA with premultiplied alpha, rows without gaps, and keep their content. The canvas covers
    /// the region and starts with 0, 0 at its corner.
    /// </summary>
    public static void Paint<TState>(
        Span<byte> pixels,
        PixelSize size,
        Cell region,
        TState state,
        PaintAction<TState> action
    )
        where TState : allows ref struct
    {
        if (size.Width is < 1 or > LargestSide || size.Height is < 1 or > LargestSide)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "The picture has no valid size.");
        }
        if (pixels.Length != size.Width * size.Height * 4)
        {
            throw new ArgumentException(
                "The length of the pixels does not fit the size of the picture.",
                nameof(pixels)
            );
        }
        if (
            region.X < 0
            || region.Y < 0
            || region.Width < 1
            || region.Height < 1
            || region.Width > size.Width - region.X
            || region.Height > size.Height - region.Y
        )
        {
            throw new ArgumentOutOfRangeException(nameof(region), region, "The region is not inside the picture.");
        }
        var info = new SKImageInfo(region.Width, region.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var start = (region.Y * size.Width + region.X) * 4;
        fixed (byte* address = pixels)
        {
            using var surface = SKSurface.Create(info, (nint)(address + start), size.Width * 4)
                ?? throw new InvalidOperationException("Skia could not create a surface.");
            action(surface.Canvas, state);
        }
    }
}

/// <summary>One path that is filled and drawn again and again, without a managed object per shape.</summary>
/// <remarks>
/// <para>
/// Why our own calls: SkiaSharp creates a managed object of 80 to 88 bytes with a finalizer for each path, also
/// when an <see cref="SKPath"/> is reused. A map has up to 2 million paths. The functions are those that
/// SkiaSharp itself calls, from the same library in the same version.
/// </para>
/// <para>
/// Why this is safe: this object is the only owner of its two native objects. Each is freed in one place,
/// its field is cleared in the same step, and Dispose can be called twice. Points are pinned during the call,
/// their number comes from the length of the span, and Skia copies them. Canvas and paint are kept alive until
/// the call has returned, and a disposed one (handle zero) is refused. The finalizer frees what was forgotten:
/// no memory of ours is involved, and every method keeps this object alive to its end.
/// </para>
/// <para>Not safe for several threads. It lives in the state of a CPU slot, which one thread uses at a time.</para>
/// </remarks>
internal sealed unsafe partial class SkiaPath : IDisposable
{
    private nint _builder;
    private nint _path;

    public SkiaPath()
    {
        _builder = NewBuilder();
        if (_builder == 0)
        {
            throw new InvalidOperationException("Skia could not create a path.");
        }
    }

    ~SkiaPath() => Free();

    /// <summary>Forgets the last shape. The fill rule is non-zero, the default of Skia.</summary>
    public void Clear()
    {
        ObjectDisposedException.ThrowIf(_builder == 0, this);
        if (_path == 0)
        {
            ResetBuilder(_builder);
        }
        else
        {
            DropPath(); // the builder has been empty since the path was taken from it
        }
        GC.KeepAlive(this);
    }

    /// <summary>Adds x0, y0, x1, y1 ... as one piece of the shape.</summary>
    public void Add(ReadOnlySpan<float> xy, bool closed)
    {
        ObjectDisposedException.ThrowIf(_builder == 0, this);
        if (xy.Length % 2 != 0)
        {
            throw new ArgumentException("A point needs two numbers.", nameof(xy));
        }
        if (_path != 0)
        {
            throw new InvalidOperationException("The shape is drawn already. Call Clear first.");
        }
        if (xy.IsEmpty)
        {
            return;
        }
        fixed (float* points = xy)
        {
            AddPoints(_builder, points, xy.Length / 2, closed ? (byte)1 : (byte)0);
        }
        GC.KeepAlive(this);
    }

    /// <summary>Draws the shape. It can be drawn several times, with different paints.</summary>
    public void Draw(SKCanvas canvas, SKPaint paint)
    {
        ObjectDisposedException.ThrowIf(_builder == 0, this);
        nint canvasHandle = canvas.Handle;
        nint paintHandle = paint.Handle;
        ObjectDisposedException.ThrowIf(canvasHandle == 0, canvas);
        ObjectDisposedException.ThrowIf(paintHandle == 0, paint);
        if (_path == 0)
        {
            _path = TakePath(_builder);
            if (_path == 0)
            {
                throw new InvalidOperationException("Skia could not create a path.");
            }
        }
        DrawPath(canvasHandle, _path, paintHandle);
        GC.KeepAlive(paint);
        GC.KeepAlive(canvas);
        GC.KeepAlive(this);
    }

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        DropPath();
        nint builder = Interlocked.Exchange(ref _builder, 0);
        if (builder != 0)
        {
            DeleteBuilder(builder);
        }
    }

    private void DropPath()
    {
        nint path = Interlocked.Exchange(ref _path, 0);
        if (path != 0)
        {
            DeletePath(path);
        }
    }

    private const string Library = "libSkiaSharp";

    [LibraryImport(Library, EntryPoint = "sk_pathbuilder_new")]
    private static partial nint NewBuilder();

    [LibraryImport(Library, EntryPoint = "sk_pathbuilder_delete")]
    private static partial void DeleteBuilder(nint builder);

    [LibraryImport(Library, EntryPoint = "sk_pathbuilder_reset")]
    private static partial void ResetBuilder(nint builder);

    [LibraryImport(Library, EntryPoint = "sk_pathbuilder_add_poly")]
    private static partial void AddPoints(nint builder, float* points, int count, byte close);

    [LibraryImport(Library, EntryPoint = "sk_pathbuilder_detach_path")]
    private static partial nint TakePath(nint builder);

    [LibraryImport(Library, EntryPoint = "sk_path_delete")]
    private static partial void DeletePath(nint path);

    [LibraryImport(Library, EntryPoint = "sk_canvas_draw_path")]
    private static partial void DrawPath(nint canvas, nint path, nint paint);
}
