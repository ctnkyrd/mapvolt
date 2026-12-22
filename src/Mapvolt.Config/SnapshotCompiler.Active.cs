using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>What the server can do now with a document that was accepted before.</summary>
/// <param name="Unchecked">
/// The layers to ask again, in the order of the document: the unavailable ones, and those that were asked for and run
/// on known facts because their source is silent.
/// </param>
/// <param name="Warnings">For the log and the operator. They may name tables and columns.</param>
public sealed record ActiveResult(
    Snapshot Snapshot,
    ImmutableArray<string> Unchecked,
    ImmutableArray<ConfigurationError> Warnings
)
{
    /// <summary>The layers whose table does not fit, all of them, in the order of the document.</summary>
    public ImmutableArray<string> Misfits { get; init; } = [];

    /// <summary>
    /// What does not fit, as <see cref="CompileResult.Errors"/> says it of a new document. <see cref="Warnings"/> has it
    /// too, as far as its limit allows, but between harmless ones.
    /// </summary>
    public ImmutableArray<ConfigurationError> Errors { get; init; } = [];
}

public static partial class SnapshotCompiler
{
    /// <summary>
    /// Compiles a document that was accepted before, whatever its sources say now. It never refuses the document: a
    /// layer that cannot be drawn now is in <see cref="Snapshot.Unavailable"/>.
    /// </summary>
    /// <param name="known">
    /// Facts by the name of the layer, of this same document. Leave out a layer whose table did not fit: if its source
    /// is silent now, it would be drawn on these facts again.
    /// </param>
    /// <param name="ask">The names of the layers to ask for; null: all.</param>
    /// <param name="time">The clock that ends a round after 30 s; null: the one of the system.</param>
    public static async ValueTask<ActiveResult> CompileActiveAsync(
        ConfigurationDocument document,
        long revision,
        IVectorSources sources,
        IProjection projection,
        CancellationToken ct,
        IReadOnlyDictionary<string, LayerFacts>? known = null,
        IReadOnlySet<string>? ask = null,
        TimeProvider? time = null
    )
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(projection);

        var model = document.Model;
        var layers = model.Layers;
        bool[] asked = [.. layers.Select(l => ask?.Contains(l.Definition.Name) ?? true)];
        var outcomes = await AskRoundAsync(layers, asked, model.Sources, sources, time ?? TimeProvider.System, ct);
        var published = Published(projection);
        Connect(projection, layers, outcomes, published, ct);
        Fate[] fates = [.. layers.Select((layer, i) => Decide(layer, outcomes[i], asked[i], known))];

        var warnings = new ErrorList();
        WarnAboutSources(model, outcomes, fates, warnings);
        var offered = CheckCrs(model, warnings);
        var result = Compose(document, revision, projection, published, outcomes, fates, offered, warnings);

        var errors = new ErrorList();
        foreach (var problem in fates.Where(f => f.IsMisfit).SelectMany(f => f.Problems))
        {
            errors.Add(problem.At, problem.Path, problem.Message);
        }

        return result with
        {
            Misfits = [.. layers.Where((_, i) => fates[i].IsMisfit).Select(l => l.Definition.Name)],
            Errors = errors.ToSorted(),
        };
    }

    /// <summary>
    /// Asks the layers that are to be asked, until all have answered or the round has run for <see cref="RoundLimit"/>.
    /// A layer that has no answer then is silent. A cancel of the caller is a cancel, also at that moment.
    /// </summary>
    /// <remarks>
    /// Each source is asked on its own, so that a slow one takes no time from the others. The waits and the questions
    /// have different tokens: a source may take long to stop a question, and nobody waits for that.
    /// </remarks>
    private static async Task<LayerOutcome[]> AskRoundAsync(
        ImmutableArray<LayerModel> layers,
        bool[] asked,
        ImmutableArray<SourceDefinition> definitions,
        IVectorSources sources,
        TimeProvider time,
        CancellationToken ct
    )
    {
        var outcomes = new LayerOutcome[layers.Length];
        var dead = new DeadSources(definitions);
        using var limit = new CancellationTokenSource(RoundLimit, time);
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        var questions = new CancellationTokenSource(); // not disposed: a question can run longer than the round
        try
        {
            await Task.WhenAll(
                Enumerable
                    .Range(0, layers.Length)
                    .Where(i => asked[i])
                    .GroupBy(i => layers[i].Definition.Source, StringComparer.Ordinal)
                    .Select(own => AskSourceAsync([.. own]))
            );
        }
        finally
        {
            StopInBackground(questions);
        }

        ct.ThrowIfCancellationRequested();
        return outcomes;

        Task AskSourceAsync(int[] own)
        {
            // In another order each time: the tables that use up one round must not be the first ones of the next.
            Random.Shared.Shuffle(own);
            return Parallel.ForEachAsync(
                own,
                new ParallelOptions { MaxDegreeOfParallelism = InspectParallelism, CancellationToken = ct },
                async (i, _) =>
                {
                    try
                    {
                        outcomes[i] = await AskAsync(layers[i], sources, dead, round.Token, questions.Token, ct);
                    }
                    catch
                    {
                        await round.CancelAsync(); // a mistake in one answer ends the round for all sources
                        throw;
                    }
                }
            );
        }
    }

    /// <summary>Cancelling runs code of the source, which can block or throw. Neither concerns the round.</summary>
    private static void StopInBackground(CancellationTokenSource questions) =>
        _ = Task.Run(() =>
        {
            try
            {
                questions.Cancel();
            }
            catch (AggregateException)
            {
                // The answer of these questions is not used any more.
            }
        });

    /// <summary>For each source that was silent: how many layers keep their facts, how many are lost, and why.</summary>
    private static void WarnAboutSources(DocumentModel model, LayerOutcome[] outcomes, Fate[] fates, ErrorList warnings)
    {
        var first = FirstMessages(model.Layers, outcomes);
        var kept = new Dictionary<string, int>(StringComparer.Ordinal);
        var off = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < outcomes.Length; i++)
        {
            if (IsSilent(outcomes[i]))
            {
                var (count, source) = (fates[i].Use is null ? off : kept, model.Layers[i].Definition.Source);
                count[source] = count.GetValueOrDefault(source) + 1;
            }
        }

        var lines = new List<SourceLines>();
        for (var s = 0; s < model.Sources.Length; s++)
        {
            var name = model.Sources[s].Name;
            var (keeps, offs) = (kept.GetValueOrDefault(name), off.GetValueOrDefault(name));
            if (keeps + offs > 0)
            {
                var message = first.GetValueOrDefault(name)
                    ?? $"Source {name} did not answer within {RoundLimit.TotalSeconds:0} s.";
                var text = LinesOf(name, keeps, offs, message, model.Layers, outcomes, _ => true, isTriedAgain: true);
                lines.Add(new SourceLines(model.SourcePositions[s], name, text));
            }
        }

        AddSourceLines(lines, warnings);
    }

    /// <summary>Builds the layers that can be drawn and lists the others, all in the order of the document.</summary>
    private static ActiveResult Compose(
        ConfigurationDocument document,
        long revision,
        IProjection projection,
        ImmutableArray<Crs> published,
        LayerOutcome[] outcomes,
        Fate[] fates,
        ImmutableArray<string> offered,
        ErrorList warnings
    )
    {
        var layers = document.Model.Layers;
        foreach (var warning in document.Warnings)
        {
            warnings.Add(new Position(warning.Line, warning.Column), warning.Path, warning.Message);
        }

        using var slot = new BorrowedSlot();
        var extents = new LayerExtents(projection, slot, published);
        var colours = new DefaultStyle.Colours();
        var inOrder = ImmutableArray.CreateBuilder<CompiledLayer>(layers.Length);
        var unavailable = ImmutableArray.CreateBuilder<UnavailableLayer>();
        var again = ImmutableArray.CreateBuilder<string>();

        // The list ends at 100 entries. What does not fit its table comes before what only waits for its source.
        foreach (var i in Enumerable.Range(0, layers.Length).OrderBy(i => IsSilent(outcomes[i])))
        {
            foreach (var problem in fates[i].Refuses ? [] : fates[i].Problems)
            {
                warnings.Add(problem.At, problem.Path, problem.Message);
            }
        }

        for (var i = 0; i < layers.Length; i++)
        {
            var (layer, fate) = (layers[i], fates[i]);
            if (fate.Refuses)
            {
                continue; // the caller reports why, and nobody sees this snapshot
            }

            if (fate.Use is { } use)
            {
                inOrder.Add(BuildAndReport(layer, use, extents, colours, warnings));
            }
            else
            {
                unavailable.Add(Unavailable(i, layer, fate, extents, colours));
            }

            if (fate.Use is null || IsSilent(outcomes[i]))
            {
                again.Add(layer.Definition.Name);
            }
        }

        var snapshot = Assemble(document, revision, offered, published, inOrder.ToImmutable()) with
        {
            Unavailable = unavailable.ToImmutable(),
        };
        return new ActiveResult(snapshot, again.ToImmutable(), warnings.ToSorted());
    }

    private static UnavailableLayer Unavailable(
        int index,
        LayerModel layer,
        Fate fate,
        LayerExtents extents,
        DefaultStyle.Colours colours
    )
    {
        // Its colour is taken all the same, so that no other layer changes its colour.
        var (_, styles) = Bind(layer, fate.Seen?.OnlyKind, colours);
        var unbound = styles.Select(style =>
            style with
            {
                Rules = [.. style.Rules.Select(rule => rule with { Condition = -1 })],
            }
        );
        var extent = fate.Extent ?? ExtentOf(layer.Definition, fate.Seen, extents);
        return new UnavailableLayer(index, layer.Definition, [.. unbound], extent, fate.Reason!);
    }

    private static readonly TimeSpan RoundLimit = TimeSpan.FromSeconds(30); // [target]

    private const string DoesNotFit = "It does not fit its table any more; the operator has to check it.";

    /// <summary>
    /// What becomes of a layer. <c>Use</c>: the facts it is drawn on; null: unavailable, for <c>Reason</c>. <c>Seen</c>:
    /// the facts that tell most about the table of an unavailable layer. <c>Extent</c>: what it showed so far.
    /// <c>Problems</c> go to the log. Without facts and without a reason the layer refuses the document, for its problems.
    /// </summary>
    private readonly record struct Fate(
        LayerFacts? Use,
        LayerFacts? Seen,
        string? Reason,
        List<LayerError> Problems,
        LayerExtent? Extent = null
    )
    {
        public bool Refuses => Use is null && Reason is null;

        public bool IsMisfit => Reason == DoesNotFit;
    }

    /// <summary>
    /// One text for an error of the table, a source that is away and a layer that the round did not reach. Another text
    /// would be another snapshot, and which layers a round reaches is chance.
    /// </summary>
    private static string CannotBeRead(string source) => $"Its table in source {source} cannot be read at the moment.";

    private static Fate Decide(
        LayerModel layer,
        LayerOutcome outcome,
        bool asked,
        IReadOnlyDictionary<string, LayerFacts>? known
    )
    {
        var name = layer.Definition.Name;
        LayerFacts? old =
            known is not null && known.TryGetValue(name, out var found) ? WithoutConditionWarning(name, found) : null;
        if (asked && !IsSilent(outcome))
        {
            // Of a table that does not fit now, the facts that were accepted tell more than the new ones.
            return outcome.Facts is null
                ? new Fate(null, old ?? outcome.Rejected, DoesNotFit, outcome.Errors)
                : new Fate(outcome.Facts, null, null, []);
        }

        // Not asked, or nobody answered: what was known.
        if (old is null)
        {
            return new Fate(null, null, CannotBeRead(layer.Definition.Source), []);
        }

        var problems = CheckColumns(layer, old, $"layers.{name}");
        return problems.Count == 0 ? new Fate(old, null, null, []) : new Fate(null, old, DoesNotFit, problems);
    }

    private static bool IsSilent(LayerOutcome outcome) => outcome.Failure is not null || outcome.Skipped;

    /// <summary>One question, which ends with the round: the end of the round is silence, a cancel of the caller is not.</summary>
    private static async Task<LayerOutcome> AskAsync(
        LayerModel layer,
        IVectorSources sources,
        DeadSources dead,
        CancellationToken round,
        CancellationToken question,
        CancellationToken caller
    )
    {
        try
        {
            return round.IsCancellationRequested
                ? new LayerOutcome(null, [], Skipped: true)
                : await CompileLayerAsync(layer, sources, dead, round, question);
        }
        catch (OperationCanceledException) when (round.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            return new LayerOutcome(null, [], Skipped: true);
        }
    }

    /// <summary>The extent that is known of an unavailable layer: from the facts, else from the document, else none.</summary>
    private static LayerExtent? ExtentOf(LayerDefinition layer, LayerFacts? seen, LayerExtents extents)
    {
        if (seen is not null)
        {
            return seen.Extent is { } box ? extents.Of(seen.Crs, box) : null;
        }

        try
        {
            return layer is { Extent: { } given, Srid: { } srid } ? extents.OfUnconnected($"EPSG:{srid}", given) : null;
        }
        catch (MapvoltException ex) when (ex.Kind == ErrorKind.UnknownCrs)
        {
            return null; // this server does not know the coordinate system of the document, or no way out of it
        }
    }
}
