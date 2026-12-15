using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Mapvolt.Config;

/// <summary>The text of a comparison for an operator.</summary>
internal static class ComparisonText
{
    private const int Window = 60;

    public static string Describe(ImmutableArray<DocumentChange> changes, int unchangedLayers, int maxLines)
    {
        if (changes.IsEmpty)
        {
            return "No change. The documents say the same; only comments or layout may differ.";
        }

        // As wide as the longest subject of all changes, shown or not, so a shorter text has the same lines.
        var width = Math.Min(24, changes.Max(c => Subject(c).Length));
        var text = new StringBuilder();
        foreach (var c in changes.Take(maxLines))
        {
            text.Append($"  {Sign(c)} {Subject(c).PadRight(width)}  {Detail(c)}\n");
        }

        if (changes.Length > maxLines)
        {
            var gone = changes.Skip(maxLines).Where(c => c.Kind == ChangeKind.Removed && IsWhole(c, "layers")).ToList();
            var names =
                string.Join(", ", gone.Take(5).Select(c => Show.Escape(c.Subject))) + (gone.Count > 5 ? ", ..." : "");
            var among =
                gone.Count == 0
                    ? ""
                    : $" ({Show.Count(gone.Count, "removed layer", "removed layers")} among them: {names})";
            text.Append($"  ... and {Show.Count(changes.Length - maxLines, "more line", "more lines")}{among}.\n");
        }

        return text.Append($"\n  {Show.Count(unchangedLayers, "layer", "layers")} unchanged.").ToString();
    }

    private static bool IsWhole(DocumentChange c, string kind) =>
        c.Path.StartsWith(kind + ".", StringComparison.Ordinal) && c.Path.IndexOf('.', kind.Length + 1) < 0;

    /// <summary>The sign belongs to the subject: the layer or source is new, is gone, or something in it changed.</summary>
    private static char Sign(DocumentChange c) =>
        c.Kind == ChangeKind.Changed || !(IsWhole(c, "layers") || IsWhole(c, "sources") || IsWhole(c, "clients")) ? '~'
        : c.Kind == ChangeKind.Added ? '+'
        : '-';

    /// <summary>A layer that is called like another subject is shown as "layer server": the path tells which it is.</summary>
    private static string Subject(DocumentChange c) =>
        c.Path.StartsWith("layers.", StringComparison.Ordinal) && c.Subject is "server" or "source" or "layers"
            ? "layer " + c.Subject
            : Show.Escape(c.Subject);

    /// <summary>
    /// What the line says. A change has only a path, so it is read here: layers.NAME.styles.NAME.rules[N].KEY. Names hold
    /// no dots (the document refuses them), so the first dots can be cut; a column may hold one, so the rest is a key.
    /// </summary>
    private static string Detail(DocumentChange c)
    {
        var parts = c.Path.Split('.', 3);
        var whole = parts.Length == 2 && parts[0] is "layers" or "sources" or "clients";
        return c.Path == "layers" ? "order changed. Capabilities list the layers in the new order."
            : whole && c.Kind == ChangeKind.Added ? $"added: {c.After}"
            : whole && c.Kind == ChangeKind.Removed
                ? parts[0] == "layers" ? "removed, no longer served. The table in the database is not touched."
                    : "removed"
            : parts[0] == "layers" && parts.Length == 3 && parts[2].StartsWith("styles", StringComparison.Ordinal)
                ? Style(c, parts[2])
            : Changed(c, parts.Length == 3 ? parts[2] : c.Path);
    }

    /// <summary>A part of a style: "styles", "styles.NAME", "styles.NAME.opacity", ".rules", ".rules[N]", ".rules[N].KEY".</summary>
    private static string Style(DocumentChange c, string path)
    {
        var parts = path.Split('.', 3);
        if (parts.Length == 1)
        {
            return $"default style {c.Before} -> {c.After}";
        }

        var style = $"style \"{Show.Escape(parts[1])}\"";
        if (parts.Length == 2)
        {
            return c.Kind == ChangeKind.Added ? $"{style} added: {c.After}" : $"{style} removed";
        }

        if (parts[2] == "rules" || !parts[2].StartsWith("rules[", StringComparison.Ordinal))
        {
            return $"{style}, {(parts[2] == "rules" ? "rules: order changed" : Changed(c, parts[2]))}";
        }

        var close = parts[2].IndexOf(']', StringComparison.Ordinal);
        var number = int.Parse(parts[2][6..close], CultureInfo.InvariantCulture) + 1;
        var key = parts[2][(close + 1)..].TrimStart('.');
        return c.Kind switch
        {
            ChangeKind.Added => $"{style}, rule {number} added: {Cut(c.After ?? "", 0)}",
            ChangeKind.Removed => $"{style}, old rule {number} removed: {Cut(c.Before ?? "", 0)}",
            _ => $"{style}, rule {number}{(c.OldRule is { } was ? $" (was {was + 1})" : "")}: {Changed(c, key)}",
        };
    }

    /// <summary>
    /// "KEY OLD -> NEW", the two values cut to the same window; the lists of cors and trusted proxies are never cut. A
    /// change that no key explains says so, without a key. A source with another connection says how many layers read it.
    /// </summary>
    private static string Changed(DocumentChange c, string key)
    {
        var (before, after) = (c.Before ?? Show.NotSet, c.After ?? Show.NotSet);
        if (before == after)
        {
            return "changed, but this text cannot say how. This is a defect of Mapvolt: please report it.";
        }

        // The window is over the text itself: the quotes of a title stay outside of it.
        var (x, y) = (Unquote(before), Unquote(after));
        var start = Start(x, y);
        var never = key is "server.cors" or "server.trusted_proxies";
        var (shownBefore, shownAfter) = never
            ? (before, after)
            : (Quote(before, Cut(x, start)), Quote(after, Cut(y, start)));
        var readers = c.Layers is { } n ? $" (read by {Show.Count(n, "layer", "layers")})" : "";
        return $"{key} {shownBefore} -> {shownAfter}{readers}";
    }

    private static string Unquote(string shown) =>
        shown.Length >= 2 && shown[0] == '"' && shown[^1] == '"' ? shown[1..^1] : shown;

    private static string Quote(string shown, string cut) => Unquote(shown) == shown ? cut : $"\"{cut}\"";

    // ---- long values: a window of 60 characters; an escape and a pair of surrogates count as one ----

    /// <summary>Where the characters of a text start: an escape is one character, a surrogate pair is one.</summary>
    private static List<int> Characters(string text)
    {
        var starts = new List<int>(text.Length + 1);
        for (var i = 0; i < text.Length; )
        {
            starts.Add(i);
            i +=
                text[i] == '\\' && i + 1 < text.Length
                    ? text[i + 1] switch
                    {
                        'u' => 6,
                        'U' => 10,
                        _ => 2,
                    }
                : char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2
                : 1;
        }

        starts.Add(text.Length);
        return starts;
    }

    /// <summary>The character where the window starts: 0 if the first difference is at 40 or before, else 20 before it.</summary>
    private static int Start(string before, string after)
    {
        if (before.Length <= Window && after.Length <= Window)
        {
            return 0;
        }

        var same = 0;
        while (same < before.Length && same < after.Length && before[same] == after[same])
        {
            same++;
        }

        var at = Characters(before).BinarySearch(same);
        var difference = at >= 0 ? at : ~at - 1;
        return difference <= 40 ? 0 : difference - 20;
    }

    private static string Cut(string text, int start)
    {
        if (start == 0 && text.Length <= Window)
        {
            return text;
        }

        var starts = Characters(text);
        var last = starts.Count - 1;
        var (from, to) = (Math.Min(start, last), Math.Min(start + Window, last));
        return (from > 0 ? "..." : "") + text[starts[from]..starts[to]] + (to < last ? "..." : "");
    }
}
