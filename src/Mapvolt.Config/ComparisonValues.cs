using System.Buffers;
using System.Globalization;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>
/// How a value looks in the text of a comparison (rules 4 and 8). The text of a value tells two values apart, so the
/// comparison compares texts: a list never joins two values into one, a text that could be read as a number is quoted.
/// </summary>
internal static class Show
{
    public const string NotSet = "(not set)";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The shortest text that reads back as the same number: 1, 1.5, 0.1.</summary>
    public static string Number(IConvertible value) => value.ToString(Inv);

    public static string Count(int count, string one, string many) =>
        $"{count.ToString("N0", Inv)} {(count == 1 ? one : many)}";

    public static string Colour(Rgba c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}{(c.A == 255 ? "" : c.A.ToString("x2"))}";

    public static string List(IEnumerable<string> shown) => $"[{string.Join(", ", shown)}]";

    /// <summary>A text in quotes: titles, abstracts, names of styles.</summary>
    public static string Quote(string text) => $"\"{Escape(text)}\"";

    private static readonly string[] OperatorWords = ["ne ", "gt ", "gte ", "lt ", "lte "];

    /// <summary>
    /// A name or a value of a condition: bare, unless it could be taken for something else. Two different values never
    /// have the same text, so it is quoted if it is empty, reads as a number, true, false or null, is "(not set)" or "~",
    /// starts or ends with a space, holds " -> ", starts with an operator and a space ("gte 5" is not the comparison),
    /// or holds a character that would join or split a list.
    /// </summary>
    public static string Word(string text) =>
        text.Length == 0
        || text.IndexOfAny([',', '[', ']', '{', '}', '"']) >= 0
        || text.StartsWith(' ')
        || text.EndsWith(' ')
        || text.Contains(" -> ", StringComparison.Ordinal)
        || text is NotSet or "~"
        || OperatorWords.Any(o => text.StartsWith(o, StringComparison.Ordinal))
        || double.TryParse(text, NumberStyles.Float, Inv, out _)
        || text.ToLowerInvariant() is "true" or "false" or "null"
            ? Quote(text)
            : Escape(text);

    public static string Value(object value) =>
        value switch
        {
            string text => Word(text),
            double real => Number(real) is var n && n.AsSpan().IndexOfAny('.', 'E') < 0 ? n + ".0" : n,
            bool flag => flag ? "true" : "false",
            _ => Number((IConvertible)value),
        };

    /// <summary>The largest unit that divides the value exactly, never rounded: 90s stays 90s, 120s is 2m. The reader gives whole milliseconds.</summary>
    public static string Duration(TimeSpan value) =>
        Exact((long)value.TotalMilliseconds, "ms", ("d", 86_400_000), ("h", 3_600_000), ("m", 60_000), ("s", 1000));

    public static string Size(long bytes) => Exact(bytes, "B", ("GB", 1L << 30), ("MB", 1L << 20), ("KB", 1L << 10));

    private static string Exact(long value, string smallest, params (string Name, long Size)[] units)
    {
        var (name, size) = units.FirstOrDefault(u => value != 0 && value % u.Size == 0, (smallest, 1));
        return Number(value / size) + name;
    }

    /// <summary>
    /// Control and format characters, line and paragraph separators, every space but the plain one, private use and lone
    /// surrogates as \u202E, those
    /// beyond the BMP as \U000E0041, a backslash and a quote with a backslash. Other letters stay.
    /// </summary>
    public static string Escape(string text)
    {
        var into = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; )
        {
            var ok = Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var used) == OperationStatus.Done;
            var code = ok ? rune.Value : text[i];
            if (code is '\\' or '"')
            {
                into.Append('\\').Append((char)code);
            }
            else if (ok && !NeedsEscape(rune))
            {
                into.Append(text, i, used);
            }
            else
            {
                into.Append(code > 0xFFFF ? $"\\U{code:X8}" : $"\\u{code:X4}");
            }

            i += used;
        }

        return into.ToString();
    }

    private static bool NeedsEscape(Rune rune) =>
        Rune.GetUnicodeCategory(rune)
            is UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.PrivateUse
        || (Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator && rune.Value != ' '); // a no-break space
}
