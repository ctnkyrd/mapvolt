using System.Text;

namespace Mapvolt.Config;

/// <summary>How values and keys appear in error texts, and the search for the nearest known word.</summary>
internal static class Display
{
    private const int MaxShown = 40;

    /// <summary>
    /// The value in quotes, cut short, without control characters. A value that looks like a connection string or
    /// holds a password is not shown: it may have been written in the wrong place.
    /// </summary>
    public static string Show(string value) => Quote(value, isKey: false);

    private static string Quote(string value, bool isKey)
    {
        // A key is hidden before anything is cut, or a cut could leave half of it.
        value = KeyForm.Mask(value);
        if (LooksSecret(value, isKey))
        {
            return "\"(hidden: it looks like a connection or a password)\"";
        }

        var builder = new StringBuilder("\"");
        var shown = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (shown == MaxShown)
            {
                builder.Append("...");
                break;
            }

            builder.Append(rune.Value is < 0x20 or 0x7f or '"' ? new Rune('?') : rune);
            shown++;
        }

        return builder.Append('"').ToString();
    }

    private static bool LooksSecret(string value, bool isKey) =>
        value.Contains("://", StringComparison.Ordinal)
        || value.Contains('@')
        || (value.Contains('=') && value.Contains(';'))
        // The word "password" is fine as a key (it is the name of the mistake), not as a value.
        || (!isKey && value.Contains("password", StringComparison.OrdinalIgnoreCase))
        || (!isKey && value.Contains("passwd", StringComparison.OrdinalIgnoreCase))
        || (!isKey && value.Contains("pwd=", StringComparison.OrdinalIgnoreCase));

    /// <summary>A count with its noun in the right form: "1 entry", "2 entries".</summary>
    public static string Count(int count, string one, string many) => $"{count:N0} {(count == 1 ? one : many)}";

    /// <summary>The text without quotes, for use inside a path.</summary>
    public static string Clip(string value) => Quote(value, isKey: true)[1..^1];

    public static string Describe(Node node) =>
        node switch
        {
            ScalarNode { Value.Length: 0, IsQuoted: false } => "an empty value",
            ScalarNode scalar => Show(scalar.Value),
            MappingNode => "a mapping",
            _ => "a list",
        };

    public static string Join(IEnumerable<string> words) => string.Join(", ", words);

    /// <summary>
    /// The candidate with the smallest edit distance (a swap of two letters counts one), when it is close
    /// enough to be a typing mistake. Otherwise null.
    /// </summary>
    public static string? Nearest(string input, IEnumerable<string> candidates)
    {
        if (input.Length == 0 || input.Length > 64)
        {
            return null;
        }

        var lower = input.ToLowerInvariant();
        var limit = Math.Clamp(lower.Length / 3, 1, 3);
        string? best = null;
        var bestDistance = int.MaxValue;
        foreach (var candidate in candidates)
        {
            var other = candidate.ToLowerInvariant();
            var distance =
                other.StartsWith(lower, StringComparison.Ordinal) && lower.Length >= 2 ? 1 : Distance(lower, other);
            if (distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        return bestDistance <= limit ? best : null;
    }

    // Optimal string alignment distance.
    private static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 3)
        {
            return int.MaxValue;
        }

        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
        {
            d[i, 0] = i;
        }

        for (var j = 0; j <= b.Length; j++)
        {
            d[0, j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }

        return d[a.Length, b.Length];
    }
}
