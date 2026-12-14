using System.Buffers;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Writes a page as GeoJSON. One object per page.</summary>
internal sealed class GeoJsonWriter(PageLayout layout) : IFeatureWriter
{
    public string ContentType => throw new NotImplementedException(layout.Layer.Definition.Name);

    public void WriteBatch(
        RawChunk rows,
        int count,
        GeometryBatch shapes,
        ReadOnlySpan<double> xy,
        IBufferWriter<byte> body
    ) => throw new NotImplementedException();

    public void WriteHead(int returned, bool more, IBufferWriter<byte> start) => throw new NotImplementedException();

    public void WriteEnd(bool more, IBufferWriter<byte> end) => throw new NotImplementedException();

    /// <summary>The whole answer of RESULTTYPE=hits.</summary>
    public void WriteHits(long matched, IBufferWriter<byte> output) => throw new NotImplementedException();
}
