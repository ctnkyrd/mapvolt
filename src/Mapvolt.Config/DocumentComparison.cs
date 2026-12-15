using System.Collections.Immutable;

namespace Mapvolt.Config;

public enum ChangeKind
{
    Added,
    Removed,
    Changed,
}

/// <summary>One difference between two documents.</summary>
/// <param name="Subject">What the line is about: "server", "source city", or the name of a layer.</param>
/// <param name="Path">As in the error messages of the document, for example "layers.parcels.styles.default.rules[1].fill".</param>
/// <param name="Before">The old value as the operator reads it; "(not set)" if the key was not there; null for a part that is new.</param>
/// <param name="After">The new value, in the same way; for a new part a short description of it.</param>
/// <param name="OldRule">For a changed rule that stands in another place now: its place before, counted from 0.</param>
/// <param name="Layers">For another connection of a source: how many layers of the new document read this source.</param>
public sealed record DocumentChange(
    ChangeKind Kind,
    string Subject,
    string Path,
    string? Before,
    string? After,
    int? OldRule = null,
    int? Layers = null
);

/// <summary>What is different between two checked documents, as data and as text for an operator.</summary>
public static class DocumentComparison
{
    /// <summary>
    /// The differences, server first, then sources, then layers. Empty if and only if both documents have the same digest.
    /// A part (server, source, layer) with the same digest is skipped, so the work follows the parts that changed.
    /// </summary>
    public static ImmutableArray<DocumentChange> Compare(ConfigurationDocument before, ConfigurationDocument after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (before.Digest == after.Digest)
        {
            return [];
        }

        var (a, b) = (before.Model, after.Model);
        var changes = new Changes { Subject = "server" };
        var (serverA, serverB) = (
            a with
            {
                Sources = [],
                Layers = [],
                Clients = [],
            },
            b with
            {
                Sources = [],
                Layers = [],
                Clients = [],
            }
        );
        if (Canonical.Document(serverA) != Canonical.Document(serverB))
        {
            changes.Part("", Flat.Server(a.Server), Flat.Server(b.Server));
            changes.Guard(0, "server");
        }

        CompareClients(changes, a, b);
        CompareSources(changes, a, b);
        CompareLayers(changes, a, b);
        changes.Subject = "server";
        changes.Guard(0, "");
        return changes.ToImmutable();
    }

    /// <summary>The differences as text, at most <paramref name="maxLines"/> lines and a line that counts the rest.</summary>
    public static string Describe(ImmutableArray<DocumentChange> changes, int unchangedLayers, int maxLines = 100) =>
        maxLines >= 1
            ? ComparisonText.Describe(changes, unchangedLayers, maxLines)
            : throw new ArgumentOutOfRangeException(
                nameof(maxLines),
                maxLines,
                $"maxLines is {maxLines}. Give at least 1: the text shows that many lines of changes and counts the rest."
            );

    /// <summary>How many layers are in both documents with the same content.</summary>
    public static int UnchangedLayers(ConfigurationDocument before, ConfigurationDocument after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var old = before.Model.Layers.ToDictionary(l => l.Definition.Name, StringComparer.Ordinal);
        return after.Model.Layers.Count(l => old.TryGetValue(l.Definition.Name, out var o) && Same(o, l));
    }

    private static bool Same(LayerModel a, LayerModel b) =>
        Canonical.Layer(a.Definition, a.Styles) == Canonical.Layer(b.Definition, b.Styles);

    /// <summary>
    /// A plain line for a client that came or went. Who may read more, and the keys of a client, are said by other checks.
    /// </summary>
    private static void CompareClients(Changes changes, DocumentModel a, DocumentModel b)
    {
        foreach (var name in b.Clients.Except(a.Clients, StringComparer.Ordinal))
        {
            changes.Subject = $"client {name}";
            changes.Add(ChangeKind.Added, $"clients.{name}", null, "a client");
        }

        foreach (var name in a.Clients.Except(b.Clients, StringComparer.Ordinal))
        {
            changes.Subject = $"client {name}";
            changes.Add(ChangeKind.Removed, $"clients.{name}", "a client");
        }
    }

    private static void CompareSources(Changes changes, DocumentModel a, DocumentModel b)
    {
        var old = a.Sources.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var now = b.Sources.ToDictionary(s => s.Name, StringComparer.Ordinal);
        // Like layers: those of the new document in its order, then the removed ones in the old order.
        foreach (
            var name in b
                .Sources.Select(s => s.Name)
                .Concat(a.Sources.Select(s => s.Name).Where(n => !now.ContainsKey(n)))
        )
        {
            (changes.Subject, var path) = ($"source {name}", $"sources.{name}");
            if (!old.TryGetValue(name, out var x))
            {
                changes.Add(ChangeKind.Added, path, null, $"postgis, connection {Show.Word(now[name].Connection)}");
            }
            else if (!now.TryGetValue(name, out var y))
            {
                changes.Add(ChangeKind.Removed, path, $"postgis, connection {Show.Word(x.Connection)}");
            }
            else if (x != y)
            {
                var start = changes.Count;
                var readers = b.Layers.Count(l => l.Definition.Source == name);
                changes.Part(path + ".", Flat.Source(x), Flat.Source(y), layers: readers == 0 ? null : readers);
                changes.Guard(start, path);
            }
        }
    }

    private static void CompareLayers(Changes changes, DocumentModel a, DocumentModel b)
    {
        var old = a.Layers.ToDictionary(l => l.Definition.Name, StringComparer.Ordinal);
        var now = b.Layers.ToDictionary(l => l.Definition.Name, StringComparer.Ordinal);
        var stayedBefore = a.Layers.Select(l => l.Definition.Name).Where(now.ContainsKey);
        var stayedAfter = b.Layers.Select(l => l.Definition.Name).Where(old.ContainsKey);
        changes.Subject = "layers";
        if (!stayedBefore.SequenceEqual(stayedAfter, StringComparer.Ordinal))
        {
            changes.Add(ChangeKind.Changed, "layers");
        }

        foreach (var layer in b.Layers.Concat(a.Layers.Where(l => !now.ContainsKey(l.Definition.Name))))
        {
            var (definition, name) = (layer.Definition, layer.Definition.Name);
            var path = $"layers.{name}";
            changes.Subject = name;
            if (!old.TryGetValue(name, out var x) && now.ContainsKey(name))
            {
                var text = $"table {Show.Word(definition.Table)} from source {Show.Word(definition.Source)}";
                changes.Add(ChangeKind.Added, path, null, text);
            }
            else if (!now.ContainsKey(name))
            {
                changes.Add(ChangeKind.Removed, path, $"table {Show.Word(definition.Table)}");
            }
            else
            {
                // No digest of the whole layer first: that would build the text of every rule once more. The keys of the
                // layer itself are listed if their digest differs; styles and rules are compared by their own texts, and
                // everything that differs in them has a line (a style is taken apart by name, a rule has its own guard).
                var start = changes.Count;
                if (Canonical.Layer(x!.Definition, []) != Canonical.Layer(definition, []))
                {
                    changes.Part(path + ".", Flat.Layer(x.Definition), Flat.Layer(definition));
                    changes.Guard(start, path);
                }

                ComparisonRules.Styles(changes, path, x, layer);
            }
        }
    }
}

/// <summary>The changes found so far, and the subject they are about.</summary>
internal sealed class Changes
{
    private readonly ImmutableArray<DocumentChange>.Builder _list = ImmutableArray.CreateBuilder<DocumentChange>();

    public string Subject { get; set; } = "";

    public int Count => _list.Count;

    public void Add(
        ChangeKind kind,
        string path,
        string? before = null,
        string? after = null,
        int? oldRule = null,
        int? layers = null
    ) => _list.Add(new DocumentChange(kind, Subject, path, before, after, oldRule, layers));

    public ImmutableArray<DocumentChange> ToImmutable() => _list.ToImmutable();

    /// <summary>The keys of two versions of one part, side by side. A key that only one has is "(not set)" in the other.</summary>
    public void Part(string prefix, Flat before, Flat after, int? oldRule = null, int? layers = null)
    {
        foreach (var (was, now) in Flat.Merge(before, after))
        {
            if (was?.Value != now?.Value)
            {
                var path = prefix + (was ?? now)!.Value.Path;
                var read = path.EndsWith(".connection", StringComparison.Ordinal) ? layers : null; // all read another database
                Add(ChangeKind.Changed, path, was?.Value ?? Show.NotSet, now?.Value ?? Show.NotSet, oldRule, read);
            }
        }
    }

    /// <summary>
    /// The safety net. The digest of this part says it changed, but its keys show nothing: a key was added to
    /// the document and not to <see cref="Flat"/>. The text says so, instead of saying nothing.
    /// </summary>
    public void Guard(int start, string path, int? oldRule = null)
    {
        if (Count == start)
        {
            Add(ChangeKind.Changed, path, "(not described)", "(not described)", oldRule);
        }
    }
}
