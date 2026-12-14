using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using Mapvolt.Core;
using SkiaSharp;

namespace Mapvolt.Render.Tests;

public sealed class PngEncoderTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 7)]
    [InlineData(17, 5)]
    [InlineData(256, 256)]
    [InlineData(1023, 301)]
    public void Two_decoders_read_the_pixels_that_were_written(int width, int height)
    {
        foreach (var opaque in new[] { true, false })
        {
            var picture = Noise(width, height, opaque);
            var png = Encode(picture, opaque);

            var expected = new uint[width * height];
            PngLines.ToRgba(MemoryMarshal.Cast<byte, uint>(picture.Pixels), MemoryMarshal.AsBytes(expected.AsSpan()));
            Assert.Equal(expected, DecodeWithSkia(png));
            Assert.Equal(expected, DecodePlainly(png, width, height, opaque));
        }
    }

    [Fact]
    public void Multiplying_again_gives_the_same_pixel()
    {
        for (var alpha = 0u; alpha < 256; alpha++)
        {
            for (var value = 0u; value <= alpha; value++)
            {
                var pixel = value | (value << 8) | (value << 16) | (alpha << 24);
                var plain = PngLines.Unpremultiply(pixel);
                Assert.Equal(alpha, plain >> 24);
                for (var shift = 0; shift < 24; shift += 8)
                {
                    Assert.Equal(value, ((plain >> shift & 255) * alpha + 127) / 255);
                }
            }
        }
    }

    [Fact]
    public void Vectors_and_plain_code_agree()
    {
        var random = new Random(1);
        for (var round = 0; round < 2_000; round++)
        {
            var pixels = new uint[random.Next(0, 70)];
            random.NextBytes(MemoryMarshal.AsBytes(pixels.AsSpan()));
            var fast = new byte[pixels.Length * 3 + PngLines.Slack];
            var plain = new byte[pixels.Length * 3];
            PngLines.ToRgb(pixels, fast);
            PngLines.ToRgbPlain(pixels, plain);
            Assert.Equal(plain, fast[..plain.Length]);

            var line = new byte[random.Next(0, 100)];
            var above = new byte[line.Length];
            random.NextBytes(line);
            random.NextBytes(above);
            var fastResult = new byte[line.Length];
            var plainResult = new byte[line.Length];
            PngLines.Subtract(line, above, fastResult);
            PngLines.SubtractPlain(line, above, plainResult);
            Assert.Equal(plainResult, fastResult);
        }
    }

    [Fact]
    public void Scaling_a_pixel_rounds_to_the_nearest()
    {
        for (var value = 0u; value < 256; value++)
        {
            for (var factor = 0u; factor < 256; factor++)
            {
                var expected = (uint)Math.Round(value * factor / 255.0);
                Assert.Equal(expected * 0x01010101u, Blending.Scale(value * 0x01010101u, factor));
            }
        }
    }

    private static FakePicture Noise(int width, int height, bool opaque)
    {
        var random = new Random(width);
        var picture = FakePicture.Empty(width, height);
        var pixels = MemoryMarshal.Cast<byte, Rgba>(picture.Pixels);
        for (var i = 0; i < pixels.Length; i++)
        {
            if (i > 0 && random.Next(3) > 0)
            {
                pixels[i] = pixels[i - 1];
                continue;
            }
            var alpha = opaque ? 255 : random.Next(256);
            pixels[i] = new Rgba(Value(), Value(), Value(), (byte)alpha);

            byte Value() => (byte)random.Next(alpha + 1);
        }
        return picture;
    }

    private static byte[] Encode(Picture picture, bool opaque)
    {
        var output = new ArrayBufferWriter<byte>();
        new PngEncoder().Encode(picture, opaque, output);
        return output.WrittenSpan.ToArray();
    }

    private static uint[] DecodeWithSkia(byte[] png)
    {
        using var codec = SKCodec.Create(new MemoryStream(png));
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = SKBitmap.Decode(codec, info);
        return MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan()).ToArray();
    }

    /// <summary>The second decoder, written from the PNG specification. It also checks every checksum.</summary>
    private static uint[] DecodePlainly(byte[] png, int width, int height, bool opaque)
    {
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        var data = new MemoryStream();
        List<string> types = [];
        for (var at = 8; at < png.Length; )
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            types.Add(System.Text.Encoding.ASCII.GetString(png, at + 4, 4));
            var crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + length));
            Assert.Equal(Crc32.HashToUInt32(png.AsSpan(at + 4, length + 4)), crc);
            if (types[^1] == "IDAT")
            {
                data.Write(png, at + 8, length);
            }
            at += length + 12;
        }
        Assert.Equal("IHDR", types[0]);
        Assert.Equal("IEND", types[^1]);

        data.Position = 0;
        using var zlib = new ZLibStream(data, CompressionMode.Decompress);
        var channels = opaque ? 3 : 4;
        var above = new byte[width * channels];
        var result = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            Assert.Equal(2, zlib.ReadByte());
            var line = new byte[width * channels];
            zlib.ReadExactly(line);
            for (var i = 0; i < line.Length; i++)
            {
                line[i] += above[i];
            }
            for (var x = 0; x < width; x++)
            {
                var p = line.AsSpan(x * channels, channels);
                result[y * width + x] = (uint)(p[0] | p[1] << 8 | p[2] << 16) | (opaque ? 255u : p[3]) << 24;
            }
            above = line;
        }
        Assert.Equal(-1, zlib.ReadByte());
        return result;
    }
}
