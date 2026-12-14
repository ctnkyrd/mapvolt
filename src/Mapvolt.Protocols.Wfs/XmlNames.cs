using System.Buffers;
using System.Globalization;
using System.Text;
using System.Xml;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Turns the name of a column into the name of an element. Every part of WFS uses this one.</summary>
internal static class XmlNames
{
    /// <summary>
    /// The only code of the rule. <paramref name="isKey"/>: a part of a key, so a dot is escaped too and the rule for
    /// the start of a name does not count.
    /// </summary>
    public static void Write(ReadOnlySpan<byte> utf8, bool isKey, IBufferWriter<byte> output)
    {
        int written = 0,
            length;
        for (var at = 0; at < utf8.Length; at += length)
        {
            Rune.DecodeFromUtf8(utf8[at..], out var rune, out length); // U+FFFD for broken bytes
            var beginsCode = rune.Value == '_' && utf8[(at + 1)..].StartsWith("x"u8);
            if (IsPlain(rune, isKey, isStart: at == 0) && !beginsCode)
            {
                continue;
            }
            output.Write(utf8[written..at]);
            WriteCode(rune, output);
            written = at + length;
        }
        output.Write(utf8[written..]);
    }

    public static string Escape(string name)
    {
        var output = new ArrayBufferWriter<byte>();
        Write(Encoding.UTF8.GetBytes(name), isKey: false, output);
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private static bool IsPlain(Rune rune, bool isKey, bool isStart)
    {
        if (!rune.IsBmp)
        {
            return false;
        }
        var c = (char)rune.Value;
        return isKey ? c != '.' && XmlConvert.IsNCNameChar(c)
            : isStart ? XmlConvert.IsStartNCNameChar(c)
            : XmlConvert.IsNCNameChar(c);
    }

    private static void WriteCode(Rune rune, IBufferWriter<byte> output)
    {
        output.Write("_x"u8);
        rune.Value.TryFormat(output.GetSpan(8), out var length, rune.IsBmp ? "X4" : "X8", CultureInfo.InvariantCulture);
        output.Advance(length);
        output.Write("_"u8);
    }
}
