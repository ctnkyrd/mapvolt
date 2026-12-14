using System.Buffers;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Turns the name of a column into the name of an element. Every part of WFS uses this one.</summary>
internal static class XmlNames
{
    /// <summary>
    /// The only code of the rule. <paramref name="isKey"/>: a part of a key, so a dot is escaped too and the rule for
    /// the start of a name does not count.
    /// </summary>
    public static void Write(ReadOnlySpan<byte> utf8, bool isKey, IBufferWriter<byte> output) =>
        throw new NotImplementedException();

    public static string Escape(string name) => throw new NotImplementedException();
}
