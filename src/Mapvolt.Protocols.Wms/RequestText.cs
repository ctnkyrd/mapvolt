using System.Text;
using System.Xml;

namespace Mapvolt.Protocols.Wms;

/// <summary>Makes foreign text safe to show in an answer.</summary>
internal static class RequestText
{
    private const int ShownLength = 40;

    /// <summary>A value of the request for an error text: quoted, at most 40 characters, no control characters.</summary>
    public static string Quote(string value)
    {
        var text = new StringBuilder("'", ShownLength + 8);
        var length = Math.Min(value.Length, ShownLength);
        if (length < value.Length && char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }
        foreach (var c in value.AsSpan(0, length))
        {
            text.Append(char.IsControl(c) ? '?' : c);
        }
        text.Append(length < value.Length ? "...'" : "'");
        return ForXml(text.ToString());
    }

    /// <summary>
    /// Replaces what XML 1.0 cannot hold even when escaped: most control characters and half surrogate pairs.
    /// The writer would otherwise throw, and one odd title would take the whole document away.
    /// </summary>
    public static string ForXml(string text)
    {
        var i = IndexOfInvalid(text, 0);
        if (i < 0)
        {
            return text;
        }
        var chars = text.ToCharArray();
        while (i >= 0)
        {
            chars[i] = '?';
            i = IndexOfInvalid(text, i + 1);
        }
        return new string(chars);
    }

    private static int IndexOfInvalid(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (XmlConvert.IsXmlChar(text[i]))
            {
                continue;
            }
            if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]))
            {
                i++;
                continue;
            }
            return i;
        }
        return -1;
    }
}
