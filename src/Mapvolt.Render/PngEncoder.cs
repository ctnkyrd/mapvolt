using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Render;

/// <summary>
/// Writes PNG: 8 bits per channel, with alpha, or without it if the picture is opaque. Every line uses the filter
/// Up, and zlib its fastest level. Holds no state.
/// </summary>
public sealed class PngEncoder : IImageEncoder
{
    public string ContentType => "image/png";

    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    public void Encode(Picture picture, bool opaque, IBufferWriter<byte> output)
    {
        var (width, height) = (picture.Size.Width, picture.Size.Height);
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.Pixels);
        ArgumentOutOfRangeException.ThrowIfNotEqual(pixels.Length, width * height);

        output.Write(Signature);
        Span<byte> head = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, width);
        BinaryPrimitives.WriteInt32BigEndian(head[4..], height);
        head[8] = 8; // bits per channel
        head[9] = opaque ? (byte)2 : (byte)6; // RGB, RGBA
        head[10] = head[11] = head[12] = 0; // zlib, the five filters, not interlaced
        WriteChunk(output, "IHDR"u8, head);

        var lineLength = width * (opaque ? 3 : 4);
        var buffer = ArrayPool<byte>.Shared.Rent(3 * (lineLength + PngLines.Slack) + 1);
        try
        {
            var above = buffer.AsSpan(0, lineLength + PngLines.Slack);
            var line = buffer.AsSpan(above.Length, above.Length);
            var filtered = buffer.AsSpan(2 * above.Length, lineLength + 1);
            above.Clear();
            filtered[0] = PngLines.Up;
            using (var zlib = new ZLibStream(new DataChunks(output), CompressionLevel.Fastest))
            {
                for (var y = 0; y < height; y++)
                {
                    var row = pixels.Slice(y * width, width);
                    if (opaque)
                    {
                        PngLines.ToRgb(row, line);
                    }
                    else
                    {
                        PngLines.ToRgba(row, line);
                    }
                    PngLines.Subtract(line[..lineLength], above[..lineLength], filtered[1..]);
                    zlib.Write(filtered);
                    var last = above;
                    above = line;
                    line = last;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        WriteChunk(output, "IEND"u8, []);
    }

    private static void WriteChunk(IBufferWriter<byte> output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var chunk = output.GetSpan(data.Length + 12)[..(data.Length + 12)];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        type.CopyTo(chunk[4..]);
        data.CopyTo(chunk[8..]);
        BinaryPrimitives.WriteUInt32BigEndian(chunk[^4..], Crc32.HashToUInt32(chunk[4..^4]));
        output.Advance(chunk.Length);
    }

    /// <summary>Takes what zlib writes, 8 KB at a time, and makes each piece a chunk of its own.</summary>
    private sealed class DataChunks(IBufferWriter<byte> output) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (!buffer.IsEmpty)
            {
                WriteChunk(output, "IDAT"u8, buffer);
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
