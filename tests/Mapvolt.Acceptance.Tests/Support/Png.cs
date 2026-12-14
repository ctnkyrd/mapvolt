using System.Buffers.Binary;
using System.IO.Compression;

namespace Mapvolt.Acceptance.Tests.Support;

public readonly record struct Pixel(byte R, byte G, byte B, byte A)
{
    /// <summary>Reads <c>#rrggbb</c> or <c>#rrggbbaa</c>.</summary>
    public static Pixel Of(string hex)
    {
        var bytes = Convert.FromHexString(hex.AsSpan(1));
        return new Pixel(bytes[0], bytes[1], bytes[2], bytes.Length == 4 ? bytes[3] : (byte)255);
    }

    /// <summary>Largest difference of one channel. Two invisible pixels are equal, whatever their colour.</summary>
    public int DistanceTo(Pixel other)
    {
        if (A == 0 && other.A == 0)
        {
            return 0;
        }
        return Math.Max(
            Math.Max(Math.Abs(R - other.R), Math.Abs(G - other.G)),
            Math.Max(Math.Abs(B - other.B), Math.Abs(A - other.A))
        );
    }

    public override string ToString() => $"#{R:x2}{G:x2}{B:x2}{A:x2}";
}

/// <summary>
/// A picture read from a PNG file by this class alone, following the PNG specification (ISO/IEC 15948). It shares no
/// code with the server. 8 bits per channel and palettes of 1 to 8 bits are enough for a map; anything else fails.
/// </summary>
public sealed class Png
{
    private readonly Pixel[] _pixels;

    private Png(int width, int height, Pixel[] pixels) => (Width, Height, _pixels) = (width, height, pixels);

    public int Width { get; }
    public int Height { get; }
    public Pixel this[int column, int row] => _pixels[row * Width + column];

    public static Png Decode(ReadOnlySpan<byte> file)
    {
        Assert.True(file.StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]), "This is not a PNG file.");
        ReadOnlySpan<byte> header = default;
        ReadOnlySpan<byte> palette = default;
        ReadOnlySpan<byte> transparency = default;
        using var packed = new MemoryStream();
        var ended = false;
        for (var at = 8; !ended; )
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(file[at..]);
            var type = System.Text.Encoding.ASCII.GetString(file.Slice(at + 4, 4));
            var data = file.Slice(at + 8, length);
            var checksum = BinaryPrimitives.ReadUInt32BigEndian(file[(at + 8 + length)..]);
            Assert.True(checksum == Crc(file.Slice(at + 4, length + 4)), $"The checksum of the chunk {type} is wrong.");
            switch (type)
            {
                case "IHDR":
                    header = data;
                    break;
                case "PLTE":
                    palette = data;
                    break;
                case "tRNS":
                    transparency = data;
                    break;
                case "IDAT":
                    packed.Write(data);
                    break;
                case "IEND":
                    ended = true;
                    break;
            }
            at += length + 12;
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(header);
        var height = BinaryPrimitives.ReadInt32BigEndian(header[4..]);
        int depth = header[8];
        int colour = header[9];
        Assert.True(header[12] == 0, "Interlaced pictures are not supported by the decoder of the tests.");
        Assert.True(depth == 8 || (colour == 3 && depth is 1 or 2 or 4), $"Unexpected depth of {depth} bits.");
        var channels = colour switch
        {
            0 or 3 => 1,
            2 => 3,
            4 => 2,
            6 => 4,
            _ => throw new InvalidDataException($"Unknown colour type {colour}."),
        };
        var stride = (width * channels * depth + 7) / 8;
        var rows = Unfilter(packed, height, stride, channels);

        var pixels = new Pixel[width * height];
        for (var y = 0; y < height; y++)
        {
            var row = rows.AsSpan(y * stride, stride);
            for (var x = 0; x < width; x++)
            {
                var i = x * channels;
                pixels[y * width + x] = colour switch
                {
                    0 => new Pixel(row[i], row[i], row[i], 255),
                    2 => new Pixel(row[i], row[i + 1], row[i + 2], 255),
                    4 => new Pixel(row[i], row[i], row[i], row[i + 1]),
                    6 => new Pixel(row[i], row[i + 1], row[i + 2], row[i + 3]),
                    _ => FromPalette(row, x, depth, palette, transparency),
                };
            }
        }
        Assert.True(transparency.IsEmpty || colour == 3, "A transparent colour without a palette is not supported.");
        return new Png(width, height, pixels);
    }

    /// <summary>Puts pictures of equal size together, row by row.</summary>
    public static Png Join(Png[][] rows)
    {
        var (width, height) = (rows[0][0].Width, rows[0][0].Height);
        var joined = new Png(
            width * rows[0].Length,
            height * rows.Length,
            new Pixel[width * rows[0].Length * height * rows.Length]
        );
        for (var y = 0; y < joined.Height; y++)
        {
            for (var x = 0; x < joined.Width; x++)
            {
                joined._pixels[y * joined.Width + x] = rows[y / height][x / width][x % width, y % height];
            }
        }
        return joined;
    }

    private static Pixel FromPalette(
        ReadOnlySpan<byte> row,
        int x,
        int depth,
        ReadOnlySpan<byte> palette,
        ReadOnlySpan<byte> transparency
    )
    {
        var bit = x * depth;
        var index = (row[bit / 8] >> (8 - depth - bit % 8)) & ((1 << depth) - 1);
        var alpha = index < transparency.Length ? transparency[index] : (byte)255;
        return new Pixel(palette[3 * index], palette[3 * index + 1], palette[3 * index + 2], alpha);
    }

    private static byte[] Unfilter(MemoryStream packed, int height, int stride, int step)
    {
        packed.Position = 0;
        using var unpacked = new ZLibStream(packed, CompressionMode.Decompress);
        var rows = new byte[height * stride];
        var empty = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var filter = unpacked.ReadByte();
            var row = rows.AsSpan(y * stride, stride);
            unpacked.ReadExactly(row);
            var above = y == 0 ? empty : rows.AsSpan((y - 1) * stride, stride);
            for (var i = 0; i < stride; i++)
            {
                int a = i >= step ? row[i - step] : 0;
                int b = above[i];
                int c = i >= step ? above[i - step] : 0;
                row[i] += filter switch
                {
                    0 => 0,
                    1 => (byte)a,
                    2 => (byte)b,
                    3 => (byte)((a + b) / 2),
                    4 => (byte)Paeth(a, b, c),
                    _ => throw new InvalidDataException($"Unknown filter {filter} in row {y}."),
                };
            }
        }
        Assert.True(unpacked.ReadByte() == -1, "The picture holds more data than its size allows.");
        return rows;
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var (da, db, dc) = (Math.Abs(p - a), Math.Abs(p - b), Math.Abs(p - c));
        return da <= db && da <= dc ? a
            : db <= dc ? b
            : c;
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : 0xEDB88320 ^ (crc >> 1);
            }
        }
        return ~crc;
    }
}
