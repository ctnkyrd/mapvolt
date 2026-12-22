using System.Collections.Immutable;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis;

namespace Mapvolt.Host;

/// <summary>
/// The warnings of the inspections as lines for the log: each once per change, what matters most first, and in few
/// lines for many layers. Only the loop of the loader uses it.
/// </summary>
internal sealed class InspectionReport
{
    // By layer, the warnings of its last answer.
    private readonly Dictionary<string, ImmutableArray<string>> _said = new(StringComparer.Ordinal);

    // A right on a schema is one finding for a whole source, not one for each of its layers.
    private readonly HashSet<(string Source, string Text)> _saidOfSource = [];

    /// <summary>One line in full. <c>Source</c>: the line speaks for all of these layers of that source.</summary>
    private sealed record Finding(InspectionWarning Kind, string Text, List<string> Layers, string? Source = null);

    /// <summary>
    /// The lines for what these layers warn about that was not said before. <paramref name="answered"/> names the layers
    /// whose facts are new, and <paramref name="written"/> has what the caller has logged itself.
    /// </summary>
    public IEnumerable<string> Lines(
        Snapshot snapshot,
        Func<string, bool> answered,
        ImmutableArray<ConfigurationError> written
    )
    {
        var logged = written.Select(w => w.Message).ToHashSet(StringComparer.Ordinal);
        var news = new List<Finding>();
        var ofSource = new Dictionary<(string Source, string Text), Finding>();
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var layer in snapshot.InOrder.Where(l => answered(l.Definition.Name)))
        {
            var (name, source) = (layer.Definition.Name, layer.Definition.Source);
            var before = _said.GetValueOrDefault(name, []);
            _said[name] = layer.Facts.Warnings;
            sources.Add(source);
            var prefix = $"Layer {name}: ";
            foreach (var warning in layer.Facts.Warnings)
            {
                var kind = InspectionWarnings.KindOf(warning);
                var text = warning.StartsWith(prefix, StringComparison.Ordinal) ? warning[prefix.Length..] : warning;
                if (kind == InspectionWarning.SchemaWriters)
                {
                    if (!ofSource.TryGetValue((source, text), out var finding))
                    {
                        ofSource.Add((source, text), finding = new Finding(kind, text, [], source));
                        if (!_saidOfSource.Contains((source, text)))
                        {
                            news.Add(finding);
                        }
                    }
                    finding.Layers.Add(name);
                }
                else if (!before.Contains(warning) && !logged.Contains(warning))
                {
                    news.Add(new Finding(kind, text, [name]));
                }
            }
        }

        // What an answering source no longer warns about is news when it comes back.
        _saidOfSource.RemoveWhere(s => sources.Contains(s.Source));
        _saidOfSource.UnionWith(ofSource.Keys);

        var lines = new List<string>();
        foreach (var kind in news.GroupBy(f => f.Kind).OrderBy(g => g.Key))
        {
            var all = kind.ToList();
            if (all.Count <= SnapshotLoader.MostNamesInALine)
            {
                lines.AddRange(all.Select(Line));
                continue;
            }

            var rest = all.Skip(1).SelectMany(f => f.Layers).ToHashSet(StringComparer.Ordinal);
            string[] names = [.. snapshot.InOrder.Select(l => l.Definition.Name).Where(rest.Contains)];
            lines.Add(
                $"{Line(all[0])} {all.Count - 1:N0} more warnings of this kind, in "
                    + $"{SnapshotLoader.Counted(names.Length, "layer", "layers")}: {Named(names)}."
            );
        }

        // The names of tables, columns and roles come from the database.
        return lines.Select(Draft.Visible);
    }

    private static string Line(Finding finding)
    {
        var line = $"layers.{finding.Layers[0]}: {finding.Text}";
        var others = finding.Layers.Count - 1;
        return finding.Source is null || others == 0
            ? line
            : $"{line} {SnapshotLoader.Counted(others, "more layer", "more layers")} of source {finding.Source} "
                + $"{(others == 1 ? "is" : "are")} at the same risk.";
    }

    /// <summary><c>a, b and c</c>; with more than ten, ten and how many others.</summary>
    private static string Named(string[] names)
    {
        const int Most = SnapshotLoader.MostNamesInALine;
        var others = names.Length - Most;
        return others > 0
                ? $"{string.Join(", ", names.Take(Most))} and {SnapshotLoader.Counted(others, "other", "others")}"
            : names.Length == 1 ? names[0]
            : $"{string.Join(", ", names[..^1])} and {names[^1]}";
    }
}
