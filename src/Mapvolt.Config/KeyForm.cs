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
    /// One error for each key of the raw text, at the first character of its prefix, counted in lines as YAML counts
    /// them (CR LF, CR and LF each end a line). It runs before the reader, so a key is never lost behind its errors. It
    /// looks for line ends only between two keys, and stops at the first key that does not fit the list of errors.
    /// </summary>
    /// <returns>The keys that were found, so that a value that shows the same key is not reported twice.</returns>
    public static HashSet<string> Report(string text, ErrorList errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!text.Contains("1_", StringComparison.Ordinal))
        {
            return seen;
        }

        var (line, lineStart, from) = (1, 0, 0);
        foreach (var match in Pattern().EnumerateMatches(text))
        {
            var between = text.AsSpan(from, match.Index - from);
            for (var i = between.IndexOfAny('\r', '\n'); i >= 0; i = between.IndexOfAny('\r', '\n'))
            {
                var length = between[i] == '\r' && i + 1 < between.Length && between[i + 1] == '\n' ? 2 : 1;
                line++;
                lineStart = from + i + length;
                from += i + length;
                between = between[(i + length)..];
            }

            from = match.Index + match.Length;
            if (errors.IsFull)
            {
                errors.Add(new Position(line, match.Index - lineStart + 1), "", Message); // marks the list as cut
                break;
            }

            seen.Add(text.Substring(match.Index + 5, 43));
            errors.Add(new Position(line, match.Index - lineStart + 1), "", Message);
        }

        return seen;
    }

    /// <summary>One error for each scalar that holds a key the raw text did not show: behind a YAML escape or a fold.</summary>
    public static void ReportValues(Node? root, HashSet<string> seen, ErrorList errors)
    {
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
