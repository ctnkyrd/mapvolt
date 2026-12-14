using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>The id of a feature, the same in GML and GeoJSON: the layer and the texts of its key, joined by dots.</summary>
internal static class FeatureId
{
    /// <summary>For the writers: the key stands in the first columns of the row. Makes no object.</summary>
    public static void Write(CompiledLayer layer, RawChunk rows, int row, IBufferWriter<byte> output)
    {
        Encoding.UTF8.GetBytes(layer.Definition.Name, output);
        for (var part = 0; part < layer.Facts.Key.Length; part++)
        {
            if (!rows.TryValue(row, part, out var text))
            {
                throw NoKey(layer);
            }
            WritePart(text, output);
        }
    }

    /// <summary>For error texts.</summary>
    public static string Of(CompiledLayer layer, ImmutableArray<string?> key)
    {
        var output = new ArrayBufferWriter<byte>();
        Encoding.UTF8.GetBytes(layer.Definition.Name, output);
        foreach (var part in key)
        {
            WritePart(Encoding.UTF8.GetBytes(part ?? throw NoKey(layer)), output);
        }
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private static void WritePart(ReadOnlySpan<byte> text, IBufferWriter<byte> output)
    {
        output.Write("."u8);
        XmlNames.Write(text, isKey: true, output);
    }

    private static WfsException NoKey(CompiledLayer layer) =>
        new(
            WfsException.OperationProcessingFailed,
            "GetFeature",
            $"Layer {layer.Definition.Name}: a row has no value in its key, so it has no id. "
                + "Ask the operator to choose another key."
        );
}
