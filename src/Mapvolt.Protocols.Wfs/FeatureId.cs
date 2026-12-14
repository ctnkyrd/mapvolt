using System.Buffers;
using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>The id of a feature, the same in GML and GeoJSON: the layer and the texts of its key, joined by dots.</summary>
internal static class FeatureId
{
    /// <summary>For the writers: the key stands in the first columns of the row. Makes no object.</summary>
    public static void Write(CompiledLayer layer, RawChunk rows, int row, IBufferWriter<byte> output) =>
        throw new NotImplementedException();

    /// <summary>For error texts.</summary>
    public static string Of(CompiledLayer layer, ImmutableArray<string?> key) => throw new NotImplementedException();
}
