using System.Buffers;

namespace Mapvolt.Core;

// ---- output ----
public interface IImageEncoder
{
    string ContentType { get; }
    void Encode(Picture picture, bool opaque, IBufferWriter<byte> output);
}

/// <summary>
/// Writes one page and is used for no other. Whoever makes it gives it the layer, the columns of the query and the CRS
/// of the answer.
/// </summary>
public interface IFeatureWriter
{
    string ContentType { get; }

    /// <summary>
    /// Writes the first <paramref name="count"/> rows and no later one, although <paramref name="shapes"/> may have
    /// their shapes. <paramref name="xy"/> replaces <c>shapes.Xy</c>: in the CRS of the answer, east first.
    /// </summary>
    void WriteBatch(RawChunk rows, int count, GeometryBatch shapes, ReadOnlySpan<double> xy, IBufferWriter<byte> body);
    void WriteHead(int returned, bool more, IBufferWriter<byte> start); // written last, sent first
    void WriteEnd(bool more, IBufferWriter<byte> end);
}
