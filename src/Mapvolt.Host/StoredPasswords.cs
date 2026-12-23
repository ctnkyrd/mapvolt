using System.Collections.Immutable;
using System.Text;

namespace Mapvolt.Host;

/// <summary>
/// Finds passwords of connections in a document, before it is stored for ever, and hides them in what is told about one.
/// A host, a user and a database do not count: their names may stand in a document.
/// </summary>
internal static class StoredPasswords
{
    /// <summary>The only type of a source. As a password it does not count where a document has to write it.</summary>
    private const string SourceType = "postgis";

    private static readonly ImmutableHashSet<string> PasswordKeys = ["password", "pwd", "psw", "sslpassword"];

    /// <summary>
    /// The lines, counted from 1, that hold a password or a whole connection text, and the source it belongs to. Each pair
    /// once, in order.
    /// </summary>
    public static ImmutableArray<(int Line, string Source)> In(
        string text,
        IEnumerable<(string Source, string Connection)> resolved
    )
    {
        var hits = resolved
            .SelectMany(r => Found(text, r.Connection).Select(f => (f.At, r.Source)))
            .OrderBy(hit => hit.At);
        var lines = new HashSet<(int Line, string Source)>();
        var (line, counted) = (1, 0);
        foreach (var (at, source) in hits)
        {
            line += text.AsSpan(counted, at - counted).Count('\n');
            counted = at;
            lines.Add((line, source));
        }
        return [.. lines.OrderBy(l => l.Line).ThenBy(l => l.Source, StringComparer.Ordinal)];
    }

    /// <summary>The text with <c>***</c> in the place of each password. One that lies in or across another goes with it.</summary>
    public static string Hide(string text, IEnumerable<(string Source, string Connection)> resolved)
    {
        var hidden = new StringBuilder();
        var end = 0;
        foreach (var (at, length) in resolved.SelectMany(r => Found(text, r.Connection)).Order())
        {
            if (at >= end)
            {
                hidden.Append(text, end, at - end).Append("***");
            }
            end = Math.Max(end, at + length);
        }
        return end == 0 ? text : hidden.Append(text, end, text.Length - end).ToString();
    }

    private static IEnumerable<(int At, int Length)> Found(string text, string connection)
    {
        var values = Secrets
            .Pairs(connection)
            .Where(pair => PasswordKeys.Contains(Secrets.Normalise(pair.Key)))
            .Select(pair => pair.Value)
            .Append(connection.Trim())
            .Where(value => value.Length > 0);
        foreach (var form in values.SelectMany(Forms).Distinct(StringComparer.Ordinal))
        {
            for (var at = 0; (at = text.IndexOf(form, at, StringComparison.Ordinal)) >= 0; at++)
            {
                if (!IsPartOfAWord(text, at, form) && !(form == SourceType && IsTypeOfASource(text, at)))
                {
                    yield return (at, form.Length);
                }
            }
        }
    }

    /// <summary>The ways in which a paste writes it: as it is, in quotes of YAML or of a connection text, in an address.</summary>
    private static IEnumerable<string> Forms(string value)
    {
        var inAddress = Uri.EscapeDataString(value);
        return
        [
            value,
            value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal),
            value.Replace("'", "''", StringComparison.Ordinal),
            value.Replace("\"", "\"\"", StringComparison.Ordinal),
            inAddress,
            // .NET escapes these five too. A browser or a person leaves them as they are.
            inAddress
                .Replace("%21", "!", StringComparison.Ordinal)
                .Replace("%27", "'", StringComparison.Ordinal)
                .Replace("%28", "(", StringComparison.Ordinal)
                .Replace("%29", ")", StringComparison.Ordinal)
                .Replace("%2A", "*", StringComparison.Ordinal),
        ];
    }

    /// <summary>Without this a short password, such as <c>gis</c>, would be in half of the words of a document.</summary>
    private static bool IsPartOfAWord(string text, int at, string form)
    {
        var end = at + form.Length;
        return (at > 0 && char.IsLetterOrDigit(form[0]) && char.IsLetterOrDigit(text[at - 1]))
            || (end < text.Length && char.IsLetterOrDigit(form[^1]) && char.IsLetterOrDigit(text[end]));
    }

    /// <summary>What stands before it is the key <c>type:</c>, with or without quotes.</summary>
    private static bool IsTypeOfASource(string text, int at)
    {
        var key = text.AsSpan(0, at).TrimEnd("\"' \t:");
        return text.AsSpan(key.Length, at - key.Length).Contains(':')
            && key.EndsWith("type", StringComparison.Ordinal)
            && (key.Length == "type".Length || key[^5] is ' ' or '\t' or '\n' or '{' or ',' or '"' or '\'');
    }
}
