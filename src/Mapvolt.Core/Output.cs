using System.Buffers;

namespace Mapvolt.Core;

// ---- output ----
public interface IImageEncoder
{
    string ContentType { get; }
    void Encode(Picture picture, bool opaque, IBufferWriter<byte> output);
}

public sealed record PageHead(CompiledLayer Layer, string SrsName, bool NorthFirst, int Returned, string? Next);

public interface IFeatureWriter
{
    string ContentType { get; }
    void WriteBatch(GeometryBatch batch, RawChunk attributes, PageHead head, IBufferWriter<byte> body);
    void WriteHead(PageHead head, IBufferWriter<byte> start); // written last, sent first
    void WriteEnd(PageHead head, IBufferWriter<byte> end);
}
