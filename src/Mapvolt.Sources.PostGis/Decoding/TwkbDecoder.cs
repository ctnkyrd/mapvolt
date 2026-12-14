using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Decoding;

/// <summary>Tiny WKB (https://github.com/TWKB/Specification): rounded coordinates as differences.</summary>
internal static class TwkbDecoder
{
    private const int HasBox = 0x01;
    private const int HasSize = 0x02;
    private const int HasIds = 0x04;
    private const int HasMoreDimensions = 0x08;
    private const int IsEmpty = 0x10;

    private static ReadOnlySpan<double> PowersOfTen => [1, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8];

    public static void Walk<TSink>(ref ByteCursor bytes, ref TSink sink, int depth = 0)
        where TSink : struct, IShapeSink, allows ref struct
    {
        var first = bytes.Byte();
        var type = first & 0x0F;
        var digits = ZigZag(first >> 4);
        var flags = bytes.Byte();
        var dimensions = 2;
        if ((flags & HasMoreDimensions) != 0)
        {
            var extra = bytes.Byte();
            dimensions += (extra & 1) + ((extra >> 1) & 1);
        }

        if ((flags & HasSize) != 0)
        {
            bytes.VarUInt();
        }

        if ((flags & HasBox) != 0)
        {
            bytes.SkipVarInts(2 * dimensions);
        }

        if (bytes.Failed || type is < 1 or > 7 || depth > GeometryDecoder.DeepestCollection)
        {
            bytes.Fail();
            return;
        }

        if ((flags & IsEmpty) != 0)
        {
            return;
        }

        var count = 1;
        if (type >= 4)
        {
            // Smallest item: a point is one byte per dimension, a collection member has a header of two.
            var smallest =
                type == 4 ? dimensions
                : type == 7 ? 2
                : 1;
            count = bytes.Checked(bytes.VarUInt(), smallest);
            if ((flags & HasIds) != 0)
            {
                bytes.SkipVarInts(count);
            }
        }

        if (type == 7)
        {
            for (var i = 0; i < count && !bytes.Failed; i++)
            {
                Walk(ref bytes, ref sink, depth + 1);
            }

            return;
        }

        var kind = KindOf(type);
        var wanted = sink.Wants(kind);
        var pen = new Pen(dimensions, digits); // differences run on over all rings of one geometry
        for (var i = 0; i < count && !bytes.Failed; i++)
        {
            if (wanted)
            {
                sink.BeginPart(kind);
            }

            var rings = kind == GeometryKind.Polygon ? bytes.Checked(bytes.VarUInt(), 1) : 1;
            for (var r = 0; r < rings && !bytes.Failed; r++)
            {
                var points = kind == GeometryKind.Point ? 1 : bytes.Checked(bytes.VarUInt(), dimensions);
                var target = wanted ? sink.Ring(points) : default;
                if (target.IsEmpty)
                {
                    bytes.SkipVarInts((long)points * dimensions);
                }
                else
                {
                    pen.Read(ref bytes, target);
                }

                if (wanted && !bytes.Failed)
                {
                    sink.EndRing();
                }
            }

            if (wanted)
            {
                sink.EndPart();
            }
        }
    }

    /// <summary>Empty for a collection. The bytes were checked before.</summary>
    public static GeometryKind KindOf(ReadOnlySpan<byte> bytes) => KindOf(bytes[0] & 0x0F);

    private static GeometryKind KindOf(int type) =>
        type switch
        {
            1 or 4 => GeometryKind.Point,
            2 or 5 => GeometryKind.Line,
            3 or 6 => GeometryKind.Polygon,
            _ => GeometryKind.Empty,
        };

    private static int ZigZag(int value) => (value >> 1) ^ -(value & 1);

    private ref struct Pen(int dimensions, int digits)
    {
        // Division by a whole power of ten gives the double nearest to the decimal number; a factor of 0.01 would not.
        private readonly double _divisor = digits > 0 ? PowersOfTen[digits] : 1;
        private readonly double _factor = digits < 0 ? PowersOfTen[-digits] : 1;
        private long _x;
        private long _y;

        public void Read(ref ByteCursor bytes, Span<double> target)
        {
            for (var i = 0; i + 1 < target.Length; i += 2)
            {
                _x = unchecked(_x + bytes.VarInt());
                _y = unchecked(_y + bytes.VarInt());
                for (var skipped = 2; skipped < dimensions; skipped++)
                {
                    bytes.VarInt();
                }

                target[i] = _x * _factor / _divisor;
                target[i + 1] = _y * _factor / _divisor;
            }
        }
    }
}
