using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>The picture of one map in a block of its lease.</summary>
internal sealed class NativePicture : Picture
{
    private readonly INativeBlock _block;

    private NativePicture(INativeBlock block) => _block = block;

    public override Span<byte> Pixels => _block.Span;

    public static NativePicture Create(MapView view, Rgba? background, IMemoryLease memory)
    {
        var (size, box) = (view.Size, view.Box);
        var block = memory.Rent(checked(size.Width * size.Height * 4));
        var color = background ?? default;
        // A block holds whatever was there before, so every pixel is written.
        MemoryMarshal
            .Cast<byte, Rgba>(block.Span)
            .Fill(
                new Rgba(
                    Premultiply(color.R, color.A),
                    Premultiply(color.G, color.A),
                    Premultiply(color.B, color.A),
                    color.A
                )
            );
        return new NativePicture(block)
        {
            Size = size,
            GridX = NearestPixel(box.MinX * (size.Width / (box.MaxX - box.MinX))),
            GridY = NearestPixel(-box.MaxY * (size.Height / (box.MaxY - box.MinY))),
        };
    }

    public override void Dispose() => _block.Dispose();

    /// <summary>
    /// The one place where the position of a picture in whole pixels follows from its box. <paramref name="corner"/>
    /// is the distance in pixels from the origin of the CRS to the left or the upper edge, growing to the east and to
    /// the south, so it is negative west and north of the origin.
    /// </summary>
    /// <remarks>
    /// A corner at a fraction of a pixel goes to the nearest pixel. Two pictures whose corners have the same fraction
    /// must go the same way, or they would not line up. Exactly half a pixel is common (a picture with an odd
    /// width round a tile corner), and the last digits of the box decide whether it arrives as 0.4999999 or 0.5. So
    /// a little less than half goes up as well.
    /// </remarks>
    private static long NearestPixel(double corner)
    {
        const double AlmostHalf = 0.5 - 1.0 / 512;
        return (long)Math.Ceiling(corner - AlmostHalf); // beyond a long: its largest value. Not a number: 0
    }

    private static byte Premultiply(byte value, byte alpha) => (byte)((value * alpha + 127) / 255);
}
