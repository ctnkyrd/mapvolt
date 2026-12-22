using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

public static partial class SnapshotCompiler
{
    private const int MostCauses = 10;
    private const int MostNames = 10;

    /// <summary>The lines for one source, and where they belong in the document.</summary>
    private readonly record struct SourceLines(Position At, string Source, ImmutableArray<string> Lines);

    /// <summary>
    /// The first line of every source comes before any second one: the list ends at 100 entries, so no source loses its
    /// first line. Sorting puts the lines of one source together again.
    /// </summary>
    private static void AddSourceLines(IReadOnlyCollection<SourceLines> all, ErrorList warnings)
    {
        foreach (var source in all)
        {
            warnings.Add(source.At, $"sources.{source.Source}", source.Lines[0]);
        }

        foreach (var source in all)
        {
            foreach (var line in source.Lines.Skip(1))
            {
                warnings.Add(source.At, $"sources.{source.Source}", line);
            }
        }
    }

    /// <summary>
    /// The text after the names of its own source and layer, with which <c>IVectorSource.InspectAsync</c> starts an error
    /// of one table. Null if it does not start so. Only the lines of the log depend on this.
    /// </summary>
    private static string? CauseOf(LayerDefinition layer, string message)
    {
        var start = $"Source {layer.Source}, layer {layer.Name}: ";
        return message.StartsWith(start, StringComparison.Ordinal) ? message[start.Length..] : null;
    }

    /// <summary>
    /// What the operator reads about a source that did not answer for some layers. When the source is up and only tables
    /// failed, one line for each cause with the layers that have it, the most frequent one first. Otherwise one line with
    /// <paramref name="message"/>: after a dead source, chance decides which layers were asked.
    /// </summary>
    /// <param name="counted">False for a layer that is refused: it has an entry among the errors.</param>
    private static ImmutableArray<string> LinesOf(
        string source,
        int kept,
        int unavailable,
        string message,
        ImmutableArray<LayerModel> layers,
        LayerOutcome[] outcomes,
        Func<int, bool> counted,
        bool isTriedAgain
    )
    {
        var own = Enumerable.Range(0, layers.Length).Where(i => layers[i].Definition.Source == source).ToList();
        var failed = own.Where(i => outcomes[i].Failure is not null && counted(i))
            .Select(i =>
                (
                    Name: layers[i].Definition.Name,
                    Text: outcomes[i].Failure!.Message,
                    Cause: CauseOf(layers[i].Definition, outcomes[i].Failure!.Message)
                )
            )
            .ToList();
        if (own.Exists(i => outcomes[i].Failure is { Kind: ErrorKind.SourceUnavailable }) || failed.Count == 0)
        {
            return [SourceWarning(source, kept, unavailable, message)];
        }

        if (failed.TrueForAll(f => f.Cause is null))
        {
            // Not the message: it can be that of a layer that is refused.
            return [SourceWarning(source, kept, unavailable, failed[0].Text)];
        }

        // Both sorts are stable, so the order of the document decides between causes of equally many layers.
        var causes = failed
            .GroupBy(f => (IsOfLayer: f.Cause is not null, Text: f.Cause ?? f.Text))
            .OrderByDescending(g => g.Count())
            .Select(g => (g.Key.IsOfLayer, g.First().Text, Names: g.Select(f => f.Name).ToArray()))
            .ToList();
        var texts = causes.Take(MostCauses).Select(c => c.Text + Others(c.IsOfLayer, c.Names)).ToList();

        var late = own.Count(i => outcomes[i].Skipped && counted(i));
        var first =
            SourceWarning(source, kept, unavailable, texts[0])
            + (late > 0 ? $" {Display.Count(late, "more layer was", "more layers were")} not checked in time." : "")
            + (isTriedAgain ? " The server tries again by itself." : "");
        var lines = ImmutableArray.CreateBuilder<string>();
        lines.Add(first);
        lines.AddRange(texts.Skip(1).Select(t => $"sources.{source}: {t}"));

        var rest = causes.Skip(MostCauses).SelectMany(c => c.Names).ToHashSet(StringComparer.Ordinal);
        if (rest.Count > 0)
        {
            string[] names = [.. failed.Select(f => f.Name).Where(rest.Contains)];
            var have = Display.Count(names.Length, "more layer has another error", "more layers have other errors");
            lines.Add($"sources.{source}: {have}: {Named(names)}.");
        }

        return lines.ToImmutable();
    }

    private static string Others(bool isOfLayer, string[] names)
    {
        if (!isOfLayer)
        {
            return $" {Display.Count(names.Length, "layer has", "layers have")} this error: {Named(names)}.";
        }

        return names.Length == 1
            ? ""
            : $" {Display.Count(names.Length - 1, "more layer has", "more layers have")} the same error: {Named(names[1..])}.";
    }

    /// <summary><c>a, b and c</c>; with more than ten, ten and how many others.</summary>
    private static string Named(string[] names)
    {
        var others = names.Length - MostNames;
        return others > 0 ? $"{string.Join(", ", names.Take(MostNames))} and {Display.Count(others, "other", "others")}"
            : names.Length == 1 ? names[0]
            : $"{string.Join(", ", names[..^1])} and {names[^1]}";
    }
}
