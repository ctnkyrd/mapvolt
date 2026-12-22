using System.Globalization;
using System.Text;

namespace Mapvolt.Sources.PostGis;

/// <summary>Text of the database that goes into a text of ours. Whoever may write it there chooses it.</summary>
internal static class ForeignText
{
    /// <summary>
    /// The first characters, at most <paramref name="most"/>. A viewer of the log can show a line break, or reorder the
    /// text, for control characters, NEL included, line and paragraph separators and format characters. Each UTF-16
    /// code unit of one becomes a space, so the length stays.
    /// </summary>
    public static string Visible(string text, int most)
    {
        // A pair of surrogates stays whole, so the cut drops a pair that crosses the limit.
        var length = Math.Min(text.Length, most);
        length -= length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1]) ? 1 : 0;
        return string.Create(length, text, static (span, text) =>
        {
            var i = 0;
            foreach (var rune in text.AsSpan(0, span.Length).EnumerateRunes())
            {
                var size = rune.Utf16SequenceLength;
                if (
                    Rune.GetUnicodeCategory(rune)
                    is UnicodeCategory.Control
                        or UnicodeCategory.LineSeparator
                        or UnicodeCategory.ParagraphSeparator
                        or UnicodeCategory.Format
                )
                {
                    span.Slice(i, size).Fill(' ');
                }
                else
                {
                    text.AsSpan(i, size).CopyTo(span[i..]);
                }

                i += size;
            }
        });
    }
}
