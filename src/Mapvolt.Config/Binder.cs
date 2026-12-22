using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>A mapping of the document whose keys were checked against the list of known keys.</summary>
internal sealed class Section(string path, Position at, Dictionary<string, Node> values, IReadOnlyList<Entry> entries)
{
    public string Path { get; } = path;
    public Position At { get; } = at;

    /// <summary>All entries in the order of the document, also of those without a fixed list of keys.</summary>
    public IReadOnlyList<Entry> Entries { get; } = entries;

    public Node? Get(string key) => values.GetValueOrDefault(key);

    public string PathOf(string key) => Path.Length == 0 ? key : $"{Path}.{key}";
}

/// <summary>
/// Turns the nodes into the checked model. Every mistake is reported and the binder goes on, so one run
/// lists all errors. The model is used only when there are none.
/// </summary>
internal sealed partial class Binder(ErrorList errors)
{
    private const string TopKeys = "version, server, wfs, limits, clients, sources, layers";

    /// <summary>What the document itself makes doubtful. Read after <see cref="Bind"/>.</summary>
    public ErrorList Warnings { get; } = new();

    public DocumentModel? Bind(Node root)
    {
        if (root.Broken)
        {
            return null;
        }

        if (root is not MappingNode top)
        {
            errors.Add(root.At, "", $"The document must be a mapping with the keys {TopKeys}.");
            return null;
        }

        // A newer document may use keys this server does not know: its other keys would only produce noise.
        var versionEntry = top.Entries.FirstOrDefault(e => e.Key.Value == "version");
        if (
            versionEntry.Value is ScalarNode versionNode
            && Scalars.Classify(versionNode, out _, out var number, out _) == ScalarKind.Int
            && number > FormatVersion
        )
        {
            errors.Add(
                versionNode.At,
                "version",
                $"version: the document says version {number}, but this server reads version {FormatVersion}. "
                    + $"Use a server that reads version {number}, or write the document for version {FormatVersion}."
            );
            return null;
        }

        var section = Open(top, "", ["version", "server", "wfs", "limits", "clients", "sources", "layers"]);
        if (section is null)
        {
            return null;
        }

        if (section.Get("version") is { } versionValue)
        {
            ReadVersion(versionValue);
        }
        else
        {
            errors.Add(top.At, "version", $"version: missing. Write `version: {FormatVersion}` first in the document.");
        }

        var (server, crsPositions) = BindServer(
            OpenSection(section, "server", ["title", "public_url", "trusted_proxies", "cors", "crs"])
        );
        var wfs = OpenSection(section, "wfs", ["namespace"]);
        if (wfs.Get("namespace") is { } namespaceNode)
        {
            server = server with { FeatureNamespace = ReadNamespace(namespaceNode, "wfs.namespace") };
        }

        var limits = BindLimits(
            OpenSection(section, "limits", ["deadline", "live_rows", "waiting_bytes", "page_features", "picture_side"])
        );
        server = server with { Limits = limits };

        var clients = BindClients(section.Get("clients"));
        var (sources, sourcePositions) = BindSources(OpenSection(section, "sources", null));
        var layers = BindLayers(
            OpenSection(section, "layers", null),
            sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal),
            clients
        );
        WarnAboutUnusedClients(clients, layers);
        return new DocumentModel(server, crsPositions, sources, sourcePositions, layers, [.. clients?.Names ?? []]);
    }

    public const int FormatVersion = 1;

    private void ReadVersion(Node node)
    {
        if (node.Broken)
        {
            return;
        }

        if (node is ScalarNode scalar && Scalars.Classify(scalar, out _, out var number, out _) == ScalarKind.Int)
        {
            if (number != FormatVersion)
            {
                errors.Add(
                    node.At,
                    "version",
                    $"version: {number} is not a version this server reads. This server reads version {FormatVersion}. Write `version: {FormatVersion}`."
                );
            }

            return;
        }

        Bad(node, "version", "is not a version number", $"Write `version: {FormatVersion}`.");
    }

    // ---- sections ----

    /// <summary>
    /// Opens a mapping and reports its unknown keys. <paramref name="allowed"/> null: any key, the caller checks them.
    /// </summary>
    private Section? Open(Node node, string path, string[]? allowed, string? hintForUnknown = null)
    {
        if (node.Broken)
        {
            return null;
        }

        var label = path.Length == 0 ? "The document" : path;
        if (node is not MappingNode mapping)
        {
            errors.Add(
                node.At,
                path,
                $"{label}: {Display.Describe(node)} is not a mapping. "
                    + (allowed is null ? "Write one entry per name." : $"Allowed keys: {Display.Join(allowed)}.")
            );
            return null;
        }

        var values = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var entry in mapping.Entries)
        {
            var key = entry.Key.Value;
            if (allowed is not null && !allowed.Contains(key))
            {
                var own = path.Length == 0 ? Display.Clip(key) : $"{path}.{Display.Clip(key)}";
                var nearest = Display.Nearest(key, allowed);
                var advice =
                    hintForUnknown is not null && LooksLikeSecret(key) ? hintForUnknown
                    : nearest is not null ? $"Did you mean \"{nearest}\"?"
                    : allowed.Length == 0 ? "This mapping holds no keys in this version."
                    : $"Allowed keys: {Display.Join(allowed)}.";
                errors.Add(entry.Key.At, own, $"{own}: unknown key \"{Display.Clip(key)}\". {advice}");
                continue;
            }

            values[key] = entry.Value;
        }

        return new Section(path, mapping.At, values, mapping.Entries);
    }

    /// <summary>A section that may be missing or empty: then it holds no key.</summary>
    private Section OpenSection(Section parent, string key, string[]? allowed)
    {
        var path = parent.PathOf(key);
        var empty = new Section(path, parent.At, [], []);
        var node = parent.Get(key);
        if (node is null or ScalarNode { IsQuoted: false, Value: "" or "~" or "null" or "Null" or "NULL" })
        {
            return empty;
        }

        return Open(node, path, allowed) ?? empty;
    }

    private static bool LooksLikeSecret(string key) =>
        key.ToLowerInvariant()
            is "password"
                or "passwd"
                or "pwd"
                or "secret"
                or "token"
                or "user"
                or "username"
                or "host"
                or "port"
                or "database"
                or "dbname"
                or "sslpassword";

    // ---- readers of values ----

    private void Bad(Node node, string path, string problem, string advice) =>
        errors.Add(node.At, path, $"{path}: {Display.Describe(node)} {problem}. {advice}");

    private string? ReadText(Node node, string path, string expects, bool allowLineBreaks = false)
    {
        if (node.Broken)
        {
            return null;
        }

        if (
            node is not ScalarNode scalar
            || (!scalar.IsQuoted && Scalars.Classify(scalar, out _, out _, out _) == ScalarKind.Null)
        )
        {
            Bad(node, path, "is not text", $"Write {expects}.");
            return null;
        }

        if (scalar.Value.Length == 0)
        {
            Bad(node, path, "is empty", $"Write {expects}, or leave the key out.");
            return null;
        }

        foreach (var c in scalar.Value)
        {
            if (char.IsControl(c) && !(allowLineBreaks && c is '\n' or '\r' or '\t'))
            {
                Bad(node, path, "holds a control character", $"Write {expects} without control characters.");
                return null;
            }
        }

        return scalar.Value;
    }

    private long? ReadInt(Node node, string path, long min, long max, string expects)
    {
        if (node.Broken)
        {
            return null;
        }

        if (
            node is ScalarNode scalar
            && Scalars.Classify(scalar, out _, out var value, out _) == ScalarKind.Int
            && value >= min
            && value <= max
        )
        {
            return value;
        }

        Bad(node, path, $"is not {expects}", $"Write a whole number from {min:N0} to {max:N0}.");
        return null;
    }

    /// <summary>A number from <paramref name="min"/> to <paramref name="max"/>; the minimum is excluded when <paramref name="open"/>.</summary>
    private double? ReadNumber(Node node, string path, double min, bool open, double max, string expects)
    {
        if (node.Broken)
        {
            return null;
        }

        if (
            node is ScalarNode scalar
            && Scalars.Classify(scalar, out _, out _, out var value) is ScalarKind.Int or ScalarKind.Float
            && (open ? value > min : value >= min)
            && value <= max
        )
        {
            return value;
        }

        var range = open
            ? $"above {min.ToString(CultureInfo.InvariantCulture)}"
            : $"from {min.ToString(CultureInfo.InvariantCulture)}";
        Bad(
            node,
            path,
            "is not a usable number",
            $"Write {expects}: a number {range} up to {max.ToString(CultureInfo.InvariantCulture)}."
        );
        return null;
    }

    private T? ReadEnum<T>(Node node, string path, (string Name, T Value)[] allowed)
        where T : struct
    {
        if (node.Broken)
        {
            return null;
        }

        if (node is ScalarNode scalar && !scalar.IsQuoted)
        {
            foreach (var (name, value) in allowed)
            {
                if (name == scalar.Value)
                {
                    return value;
                }
            }
        }

        var names = allowed.Select(a => a.Name).ToArray();
        var nearest = node is ScalarNode s ? Display.Nearest(s.Value, names) : null;
        Bad(
            node,
            path,
            "is not allowed here",
            nearest is not null
                ? $"Did you mean \"{nearest}\"? Allowed: {Display.Join(names)}."
                : $"Allowed: {Display.Join(names)}."
        );
        return null;
    }

    private List<Node>? ReadList(Node node, string path, string expects, int min, int max)
    {
        if (node.Broken)
        {
            return null;
        }

        if (node is not SequenceNode sequence)
        {
            Bad(node, path, "is not a list", $"Write {expects} in square brackets, for example [a, b].");
            return null;
        }

        if (sequence.Items.Count < min || sequence.Items.Count > max)
        {
            errors.Add(
                node.At,
                path,
                $"{path}: the list has {Display.Count(sequence.Items.Count, "entry", "entries")}. It needs {(min == max ? $"{min}" : $"{min} to {max:N0}")} {(max == 1 ? "entry" : "entries")} ({expects})."
            );
            return null;
        }

        return sequence.Items;
    }

    private Rgba? ReadColour(Node node, string path)
    {
        if (node.Broken)
        {
            return null;
        }

        if (node is ScalarNode scalar && Scalars.ColourPattern().IsMatch(scalar.Value))
        {
            var hex = scalar.Value;
            var channels = (hex.Length - 1) / 2;
            byte At(int i) =>
                byte.Parse(hex.AsSpan(1 + i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new Rgba(At(0), At(1), At(2), channels == 4 ? At(3) : (byte)255);
        }

        var advice = node is ScalarNode { IsQuoted: false, Value: "" }
            ? "The value is empty. In YAML a # starts a comment, so write the colour in quotes: \"#d05040\"."
            : "Write a colour in quotes as \"#rrggbb\" or \"#rrggbbaa\", for example \"#d05040\".";
        Bad(node, path, "is not a colour", advice);
        return null;
    }

    private TimeSpan? ReadDuration(Node node, string path, TimeSpan min, TimeSpan max, string example)
    {
        if (node.Broken)
        {
            return null;
        }

        if (node is ScalarNode scalar && Scalars.DurationPattern().Match(scalar.Value) is { Success: true } match)
        {
            var amount = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var unit = match.Groups[2].Value switch
            {
                "ms" => 1L,
                "s" => 1000L,
                "m" => 60_000L,
                "h" => 3_600_000L,
                _ => 86_400_000L,
            };
            var milliseconds = amount * unit;
            if (milliseconds >= min.TotalMilliseconds && milliseconds <= max.TotalMilliseconds)
            {
                return TimeSpan.FromMilliseconds(milliseconds);
            }
        }

        Bad(
            node,
            path,
            "is not a usable duration",
            $"Write a whole number with a unit (ms, s, m, h or d) from {FormatDuration(min)} to {FormatDuration(max)}, for example {example}."
        );
        return null;
    }

    private static string FormatDuration(TimeSpan value) =>
        value.TotalMilliseconds < 1000 ? $"{value.TotalMilliseconds:0}ms"
        : value.TotalSeconds < 60 ? $"{value.TotalSeconds:0}s"
        : value.TotalMinutes < 60 ? $"{value.TotalMinutes:0}m"
        : value.TotalHours < 48 ? $"{value.TotalHours:0}h"
        : $"{value.TotalDays:0}d";

    /// <summary>Bytes: a plain number, or a number with B, KB, MB or GB. A unit counts 1,024 times the one before.</summary>
    private long? ReadSize(Node node, string path, long min, long max)
    {
        if (node.Broken)
        {
            return null;
        }

        if (node is ScalarNode scalar && Scalars.SizePattern().Match(scalar.Value) is { Success: true } match)
        {
            var multiplier = match.Groups[2].Value.ToUpperInvariant() switch
            {
                "KB" => 1L << 10,
                "MB" => 1L << 20,
                "GB" => 1L << 30,
                _ => 1L,
            };
            var bytes = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * multiplier;
            if (bytes >= min && bytes <= max)
            {
                return bytes;
            }
        }

        Bad(
            node,
            path,
            "is not a usable size",
            $"Write a number of bytes, or a number with KB, MB or GB (1 MB is 1,048,576 bytes), from {FormatSize(min)} to {FormatSize(max)}, for example 128MB."
        );
        return null;
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes >> 30}GB"
        : bytes >= 1L << 20 ? $"{bytes >> 20}MB"
        : bytes >= 1L << 10 ? $"{bytes >> 10}KB"
        : $"{bytes}B";

    private const int MaxNameBytes = 63; // the limit of PostgreSQL for a name, in UTF-8

    /// <summary>
    /// A column name: any text of 1 to 63 bytes in UTF-8 without control characters. Spaces, quotes and capitals are
    /// allowed; the source quotes names when it writes SQL.
    /// </summary>
    private string? ReadColumn(Node node, string path)
    {
        var text = ReadText(node, path, "a column name");
        if (text is null)
        {
            return null;
        }

        if (TooLong(text))
        {
            Bad(node, path, $"is longer than {MaxNameBytes} bytes", NameLimit);
            return null;
        }

        return text;
    }

    private const string NameLimit = "Write the name of a column; PostgreSQL names are at most 63 bytes in UTF-8.";

    private static bool TooLong(string name) => System.Text.Encoding.UTF8.GetByteCount(name) > MaxNameBytes;

    /// <summary>
    /// <c>name</c> or <c>schema.name</c>, split at the first dot. Each part is 1 to 63 bytes in UTF-8 without control
    /// characters. Spaces, quotes, semicolons, capitals and Turkish letters are allowed. A name with a dot is not supported.
    /// </summary>
    private string? ReadTable(Node node, string path)
    {
        var text = ReadText(node, path, "the table as name or schema.name");
        if (text is null)
        {
            return null;
        }

        var dot = text.IndexOf('.', StringComparison.Ordinal);
        var schema = dot < 0 ? null : text[..dot];
        var name = dot < 0 ? text : text[(dot + 1)..];
        if (name.Contains('.', StringComparison.Ordinal))
        {
            Bad(
                node,
                path,
                "is not a table name",
                "A name with a dot is not supported. Write name or schema.name, with one dot at most. If the table itself has "
                    + "a dot in its name, create a view with another name WITH (security_invoker = true) and only the columns "
                    + "that may be public, and grant the user of the connection SELECT on the view. Keep security_invoker. "
                    + "PostgreSQL 14 and older do not know it. Leave WITH (...) out there, and name only columns whose every "
                    + "row may be public, because the view then also shows what is closed to that user."
            );
            return null;
        }

        if (schema is { Length: 0 } || name.Length == 0)
        {
            Bad(
                node,
                path,
                "is not a table name",
                "Write name or schema.name; both parts need at least one character."
            );
            return null;
        }

        if (TooLong(name) || (schema is not null && TooLong(schema)))
        {
            Bad(
                node,
                path,
                "is not a table name",
                $"Each part of the name is at most {MaxNameBytes} bytes in UTF-8 (the limit of PostgreSQL)."
            );
            return null;
        }

        return text;
    }

    private void ReadUniqueColumns(
        Node node,
        string path,
        out ImmutableArray<string> columns,
        List<ColumnUse> uses,
        string expects,
        int min
    )
    {
        columns = [];
        var items = node is SequenceNode ? ReadList(node, path, expects, min, 1000) : [node];
        if (items is null)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var builder = ImmutableArray.CreateBuilder<string>();
        for (var i = 0; i < items.Count; i++)
        {
            var itemPath = node is SequenceNode ? $"{path}[{i}]" : path;
            if (ReadColumn(items[i], itemPath) is not { } column)
            {
                continue;
            }

            if (!seen.Add(column))
            {
                Bad(items[i], itemPath, "appears twice", "Name each column once.");
                continue;
            }

            builder.Add(column);
            uses.Add(new ColumnUse(column, itemPath, items[i].At, UseKind.Exists, default, null));
        }

        columns = builder.ToImmutable();
    }

    private Uri? ReadAbsoluteUrl(Node node, string path)
    {
        var text = ReadText(node, path, "an address such as https://maps.example.org/gis");
        if (text is null)
        {
            return null;
        }

        if (
            Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https"
            && uri.Host.Length > 0
            && uri.UserInfo.Length == 0
            && uri.Query.Length == 0
            && uri.Fragment.Length == 0
            && !text.Any(char.IsWhiteSpace)
        )
        {
            return uri;
        }

        // The text may hold a user name and password: it is not repeated.
        errors.Add(
            node.At,
            path,
            $"{path}: the value (not shown) is not a public address. Write http:// or https:// with the host, without user name, query or fragment, for example https://maps.example.org/gis."
        );
        return null;
    }

    /// <summary>
    /// The namespace of the feature types. It is repeated at every layer and kept by clients in their projects, so
    /// only a plain address or URN is taken, and nothing that belongs to a standard.
    /// </summary>
    private string? ReadNamespace(Node node, string path)
    {
        var text = ReadText(node, path, "an address or URN such as https://maps.example.org/gis/features");
        if (text is null)
        {
            return null;
        }

        if (!IsNamespace(text, out var uri))
        {
            errors.Add(
                node.At,
                path,
                $"{path}: the value (not shown) cannot be a namespace. Write an address that starts with http://, https:// or urn:, for example https://maps.example.org/gis/features. Use only the letters a to z, digits and - . _ ~ : / with at most one #, and write any other character as % and two hex digits. A ? is not possible, because QGIS cuts the name there."
            );
            return null;
        }

        if (uri.Host.TrimEnd('.') is "www.w3.org" or "www.opengis.net")
        {
            errors.Add(
                node.At,
                path,
                $"{path}: this namespace belongs to a standard. Write an address of your own, for example https://maps.example.org/gis/features, or leave the key out."
            );
            return null;
        }

        return text;
    }

    private static bool IsNamespace(string text, out Uri uri)
    {
        uri = null!;
        return NamespaceForm().IsMatch(text) && Uri.TryCreate(text, UriKind.Absolute, out uri!);
    }

    /// <summary>
    /// <c>http://host:port/path#part</c> or <c>urn:name:rest</c>, with few characters, because a name can never be taken
    /// back: QGIS cuts at a question mark, libxml2 refuses a document with a character that no address may have, and
    /// the rest are signs of XML or of the parameter NAMESPACES. Both cases are written out, because a comparison that
    /// ignores capitals takes the Kelvin sign for a K.
    /// </summary>
    [GeneratedRegex(
        """
        ^(?: (?i:https?)://[A-Za-z0-9._~-]+(?: :[0-9]+ )?(?: /(?: [A-Za-z0-9._~:/-] | %[0-9A-Fa-f]{2} )* )?
          | (?i:urn):[A-Za-z0-9-]+:(?: [A-Za-z0-9._~:/-] | %[0-9A-Fa-f]{2} )+ )
        (?: \#(?: [A-Za-z0-9._~:/-] | %[0-9A-Fa-f]{2} )* )?\z
        """,
        RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace
    )]
    private static partial Regex NamespaceForm();
}
