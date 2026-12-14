using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Decoding;

/// <summary>
/// Well-known binary of OGC 06-103r4, section 8.2, in both byte orders, with the type numbers for Z and M, and
/// with the flags of PostGIS's extended form. Every coordinate keeps its exact bits.
/// </summary>
internal static class WkbDecoder
{
    private const uint ZFlag = 0x80000000;
    private const uint MFlag = 0x40000000;
    private const uint SridFlag = 0x20000000;
    private const int HeaderBytes = 5;

    /// <summary><paramref name="expected"/>: the type that a multi geometry demands of its members, 0 for any.</summary>
    public static void Walk<TSink>(ref ByteCursor bytes, ref TSink sink, int expected = 0, int depth = 0)
        where TSink : struct, IShapeSink, allows ref struct
    {
        var order = bytes.Byte();
        var little = order == 1;
        var code = bytes.UInt32(little);
        var dimensions = 2 + ((code & ZFlag) != 0 ? 1 : 0) + ((code & MFlag) != 0 ? 1 : 0);
        if ((code & SridFlag) != 0)
        {
            bytes.UInt32(little);
        }

        code &= ~(ZFlag | MFlag | SridFlag);
        var type = (int)(code % 1000);
        var group = code / 1000; // 1: Z, 2: M, 3: both
        if (group > 0)
        {
            dimensions = group == 3 ? 4 : 3;
        }

        if (
            bytes.Failed
            || order > 1
            || group > 3
            || type is < 1 or > 7
            || (expected != 0 && type != expected)
            || depth > GeometryDecoder.DeepestCollection
        )
        {
            bytes.Fail();
            return;
        }

        if (type >= 4)
        {
            var count = bytes.Checked(bytes.UInt32(little), HeaderBytes);
            for (var i = 0; i < count && !bytes.Failed; i++)
            {
                Walk(ref bytes, ref sink, type == 7 ? 0 : type - 3, depth + 1);
            }

            return;
        }

        var kind = (GeometryKind)type; // 1 point, 2 line, 3 polygon in both
        var wanted = sink.Wants(kind);
        if (wanted)
        {
            sink.BeginPart(kind);
        }

        var size = dimensions * sizeof(double);
        var rings = kind == GeometryKind.Polygon ? bytes.Checked(bytes.UInt32(little), sizeof(uint)) : 1;
        for (var r = 0; r < rings && !bytes.Failed; r++)
        {
            var points = kind == GeometryKind.Point ? 1 : bytes.Checked(bytes.UInt32(little), size);
            var source = bytes.Take((long)points * size);
            if (bytes.Failed || !wanted)
            {
                continue;
            }

            var target = sink.Ring(points);
            if (!target.IsEmpty)
            {
                Copy(source, target, dimensions, little);
            }

            sink.EndRing();
        }

        if (wanted)
        {
            sink.EndPart();
        }
    }

    /// <summary>Empty for a collection. The bytes were checked before.</summary>
    public static GeometryKind KindOf(ReadOnlySpan<byte> bytes)
    {
        var code = new ByteCursor(bytes[1..]).UInt32(littleEndian: bytes[0] == 1);
        return ((code & 0x0FFFFFFF) % 1000) switch
        {
            1 or 4 => GeometryKind.Point,
            2 or 5 => GeometryKind.Line,
            3 or 6 => GeometryKind.Polygon,
            _ => GeometryKind.Empty,
        };
    }

    private static void Copy(ReadOnlySpan<byte> source, Span<double> target, int dimensions, bool little)
    {
        if (dimensions == 2)
        {
            source.CopyTo(MemoryMarshal.AsBytes(target));
        }
        else
        {
            var all = MemoryMarshal.AsBytes(target);
            for (int from = 0, to = 0; to < all.Length; from += dimensions * sizeof(double), to += 2 * sizeof(double))
            {
                source.Slice(from, 2 * sizeof(double)).CopyTo(all[to..]);
            }
        }

        if (little != BitConverter.IsLittleEndian)
        {
            var bits = MemoryMarshal.Cast<double, long>(target);
            BinaryPrimitives.ReverseEndianness(bits, bits);
        }
    }
}
