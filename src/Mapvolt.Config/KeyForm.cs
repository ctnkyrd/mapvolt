using System.Text.RegularExpressions;

namespace Mapvolt.Config;

/// <summary>
/// Something of the form of an access key: <c>mvk1_</c> in any letter case and at least 43 characters of base64url,
/// wherever it stands. A document never holds one, and no error text repeats one. The letters are written out, because
/// a comparison that ignores capitals takes the Kelvin sign for a K.
/// </summary>
internal static partial class KeyForm
{
    private const string Hidden = "mvk1_(hidden)";

    [GeneratedRegex("[mM][vV][kK]1_[A-Za-z0-9_-]{43}[A-Za-z0-9_-]*", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>Every key in the text, with its place and its 43 characters.</summary>
    public static IEnumerable<(int Index, string Body)> Find(string text) =>
        text.Contains("1_", StringComparison.Ordinal)
            ? Pattern().Matches(text).Select(m => (m.Index, m.Value.Substring(5, 43)))
            : [];

    /// <summary>The text with each key replaced. Runs before any cut of a text, so no part of a key is left.</summary>
    public static string Mask(string text) =>
        text.Contains("1_", StringComparison.Ordinal) ? Pattern().Replace(text, Hidden) : text;

    /// <summary>
    /// One error for each key of the raw text, at the first character of its prefix, and one for each scalar whose value
    /// holds a key that the raw text does not show (a key behind YAML escapes or folded over a line break).
    /// </summary>
    public static void Report(string text, Node? root, ErrorList errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var line = 1;
        var lineStart = 0;
        var from = 0;
        foreach (var (index, body) in Find(text))
        {
            for (var i = text.IndexOf('\n', from); i >= 0 && i < index; i = text.IndexOf('\n', from))
            {
                line++;
                lineStart = i + 1;
                from = i + 1;
            }

            seen.Add(body);
            errors.Add(new Position(line, index - lineStart + 1), "", Message);
        }

        if (root is not null)
        {
            Walk(root, seen, errors);
        }
    }

    private const string Message =
        "This text holds an access key. A document never holds one, because the history keeps every text for ever. "
        + "Remove it, and revoke the key in the file of keys.";

    private static void Walk(Node node, HashSet<string> seen, ErrorList errors)
    {
        switch (node)
        {
            case ScalarNode scalar:
                if (Find(scalar.Value).Any(k => seen.Add(k.Body)))
                {
                    errors.Add(scalar.At, "", Message);
                }

                break;
            case MappingNode mapping:
                foreach (var entry in mapping.Entries)
                {
                    Walk(entry.Key, seen, errors);
                    Walk(entry.Value, seen, errors);
                }

                break;
            case SequenceNode sequence:
                foreach (var item in sequence.Items)
                {
                    Walk(item, seen, errors);
                }

                break;
        }
    }
}
