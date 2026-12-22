using System.Text;

namespace Mapvolt.Host;

/// <summary>
/// The rule in one sentence: every value of a resolved connection (the whole text, host, user, password, database
/// and the like) is hidden, except a host that is a loopback name, which says nothing about the network; a password
/// is hidden in every case, also when it is "localhost".
/// Removes the values of the resolved connections from any text. Every line of the log and every message of the
/// command line passes through <see cref="Clean"/>, so a driver that puts the host or the password into the message
/// of an exception, at any depth, cannot leak it. Only an <see cref="OperatorText"/> in a line stays as it is.
/// Immutable after it is made.
/// </summary>
internal sealed class Secrets
{
    private const string Replacement = "***";

    // Keys of a connection text whose value is private. Compared without case, spaces, dashes and underscores.
    private static readonly HashSet<string> PrivateKeys = new(StringComparer.Ordinal)
    {
        "host",
        "server",
        "hostname",
        "username",
        "userid",
        "user",
        "uid",
        "password",
        "pwd",
        "database",
        "db",
        "passfile",
        "sslpassword",
        "sslcertificate",
        "sslkey",
        "clientcertificate",
        "clientcertificatekey",
        "rootcertificate",
        "options",
        "krbsrvname",
    };

    // Names of a host that say nothing about the network, so the line "listening on 127.0.0.1" stays readable.
    private static readonly HashSet<string> Loopback = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "127.0.0.1",
        "::1",
        "[::1]",
    };

    private static readonly HashSet<string> HostKeys = new(StringComparer.Ordinal) { "host", "server", "hostname" };

    private readonly string[] _values;

    /// <summary>For a server without sources.</summary>
    public static Secrets None { get; } = new([]);

    /// <param name="connectionTexts">The resolved connection texts, as the driver reads them.</param>
    public Secrets(IEnumerable<string> connectionTexts)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in connectionTexts)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }
            values.Add(text.Trim());
            foreach (var (key, value) in Pairs(text))
            {
                var name = Normalise(key);
                if (PrivateKeys.Contains(name))
                {
                    AddValue(values, value, HostKeys.Contains(name));
                }
            }
        }
        // The longest first, so that a value that contains another one is removed as a whole.
        _values = [.. values.OrderByDescending(v => v.Length).ThenBy(v => v, StringComparer.Ordinal)];
    }

    /// <summary>The text without any private value. Case matters, like it does for a password.</summary>
    public string Clean(string text)
    {
        foreach (var value in _values)
        {
            text = text.Replace(value, Replacement, StringComparison.Ordinal);
        }
        return text;
    }

    /// <summary>
    /// <see cref="Clean(string)"/> for a line with a part that the operator wrote: that part stays, and what is before
    /// and after it is cleaned. The caller has masked the keys of the whole line. A line without the part, or no part,
    /// is cleaned as a whole.
    /// </summary>
    public string Clean(string line, OperatorText? kept)
    {
        var part = KeyMask.Of(kept?.ToString() ?? "");
        var at = part.Length == 0 ? -1 : line.IndexOf(part, StringComparison.Ordinal);
        return at < 0 ? Clean(line) : Clean(line[..at]) + part + Clean(line[(at + part.Length)..]);
    }

    /// <summary>
    /// Where a private value begins that starts before <paramref name="end"/> and ends after it, or
    /// <paramref name="end"/> itself. A text that is cut there before it is cleaned keeps no part of that value.
    /// </summary>
    public int StartOfValueAcross(string text, int end)
    {
        foreach (var value in _values)
        {
            // A value that is found in this span goes across the end.
            var from = Math.Max(0, end - value.Length + 1);
            var length = Math.Min(text.Length, end + value.Length - 1) - from;
            var at = text.AsSpan(from, length).IndexOf(value, StringComparison.Ordinal);
            if (at >= 0)
            {
                return from + at;
            }
        }
        return end;
    }

    private static void AddValue(HashSet<string> values, string value, bool isHost)
    {
        if (value.Length == 0)
        {
            return;
        }
        if (!isHost || !Loopback.Contains(value))
        {
            values.Add(value);
        }
        // Host=a,b names several hosts.
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!isHost || !Loopback.Contains(part))
            {
                values.Add(part);
            }
        }
    }

    private static string Normalise(string key) =>
        string.Concat(key.Where(c => c is not (' ' or '_' or '-')).Select(char.ToLowerInvariant));

    /// <summary>
    /// The pairs of <c>key=value;key=value</c>. A value may be in single or double quotes, and a quote of the same
    /// kind inside it is doubled, as the driver reads it.
    /// </summary>
    private static IEnumerable<(string Key, string Value)> Pairs(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var equals = text.IndexOf('=', i);
            if (equals < 0)
            {
                yield break;
            }
            var key = text[i..equals].Trim();
            i = equals + 1;
            while (i < text.Length && text[i] == ' ')
            {
                i++;
            }
            var value = new StringBuilder();
            if (i < text.Length && text[i] is '\'' or '"')
            {
                var quote = text[i++];
                while (i < text.Length)
                {
                    if (text[i] == quote)
                    {
                        if (i + 1 < text.Length && text[i + 1] == quote)
                        {
                            value.Append(quote);
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    value.Append(text[i++]);
                }
                while (i < text.Length && text[i] != ';')
                {
                    i++;
                }
            }
            else
            {
                var end = text.IndexOf(';', i);
                end = end < 0 ? text.Length : end;
                value.Append(text, i, end - i);
                i = end;
            }
            i++; // the semicolon
            yield return (key, value.ToString().Trim());
        }
    }
}
