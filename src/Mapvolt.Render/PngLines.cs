using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Mapvolt.Render;

/// <summary>
/// The work on one line of a PNG. The methods with vectors have a plain version beside them, used for the rest of a
/// line and compared with the fast one in a test.
/// </summary>
internal static class PngLines
{
    public const byte Up = 2;

    /// <summary>Bytes behind a line that <see cref="ToRgb"/> may write to.</summary>
    public const int Slack = 16;

    /// <summary>Opaque pixels without their alpha.</summary>
    public static void ToRgb(ReadOnlySpan<uint> pixels, Span<byte> line)
    {
        var done = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var order = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 255, 255, 255, 255);
            for (; done + 4 <= pixels.Length; done += 4)
            {
                // Writes 16 bytes, of which 12 count. The next step, or the slack, takes the rest.
                Vector128.Shuffle(Vector128.Create(pixels.Slice(done, 4)).AsByte(), order).CopyTo(line[(3 * done)..]);
            }
        }
        ToRgbPlain(pixels[done..], line[(3 * done)..]);
    }

    public static void ToRgbPlain(ReadOnlySpan<uint> pixels, Span<byte> line)
    {
        var bytes = MemoryMarshal.AsBytes(pixels);
        for (var i = 0; i < pixels.Length; i++)
        {
            line[3 * i] = bytes[4 * i];
            line[3 * i + 1] = bytes[4 * i + 1];
            line[3 * i + 2] = bytes[4 * i + 2];
        }
    }

    /// <summary>Removes the multiplication with alpha. PNG stores colours as they are.</summary>
    public static void ToRgba(ReadOnlySpan<uint> pixels, Span<byte> line)
    {
        var target = MemoryMarshal.Cast<byte, uint>(line);
        uint last = 0;
        uint lastResult = 0;
        for (var i = 0; i < pixels.Length; i++)
        {
            var pixel = pixels[i];
            if (pixel != last)
            {
                last = pixel;
                lastResult = Unpremultiply(pixel);
            }
            target[i] = lastResult;
        }
    }

    /// <summary>Rounded to the nearest, so that multiplying again gives the same pixel.</summary>
    public static uint Unpremultiply(uint pixel)
    {
        var alpha = pixel >> 24;
        if (alpha is 0 or 255)
        {
            return alpha == 0 ? 0 : pixel;
        }
        var red = Divide(pixel & 255, alpha);
        var green = Divide((pixel >> 8) & 255, alpha);
        var blue = Divide((pixel >> 16) & 255, alpha);
        return red | (green << 8) | (blue << 16) | (alpha << 24);

        static uint Divide(uint value, uint alpha) => Math.Min(255, (value * 255 + alpha / 2) / alpha);
    }

    /// <summary>The filter Up: each byte minus the one above it.</summary>
    public static void Subtract(ReadOnlySpan<byte> line, ReadOnlySpan<byte> above, Span<byte> result)
    {
        var done = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; done + 16 <= line.Length; done += 16)
            {
                (Vector128.Create(line.Slice(done, 16)) - Vector128.Create(above.Slice(done, 16))).CopyTo(
                    result[done..]
                );
            }
        }
        SubtractPlain(line[done..], above[done..], result[done..]);
    }

    public static void SubtractPlain(ReadOnlySpan<byte> line, ReadOnlySpan<byte> above, Span<byte> result)
    {
        for (var i = 0; i < line.Length; i++)
        {
            result[i] = (byte)(line[i] - above[i]);
        }
    }
}
