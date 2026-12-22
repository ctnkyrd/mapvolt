using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>What runs now: the document and the snapshot that was compiled from it.</summary>
public sealed record RunningConfiguration(ConfigurationDocument Document, Snapshot Snapshot);

/// <summary>
/// The snapshot, or the errors of the document that stop it. Never both. <c>Warnings</c> have the shape of errors,
/// do not stop anything and are for the log; they come with a snapshot and with errors.
/// </summary>
public sealed record CompileResult(
    Snapshot? Snapshot,
    ImmutableArray<ConfigurationError> Errors,
    ImmutableArray<ConfigurationError> Warnings
)
{
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(Snapshot))]
    public bool IsValid => Snapshot is not null;

    /// <summary>
    /// The sources that did not answer, in the order of the document; empty if all answered. It tells the caller
    /// "try again later" apart from "the document is wrong".
    /// </summary>
    public ImmutableArray<string> SilentSources { get; init; } = [];

    /// <summary>The layers to ask again, as in <see cref="ActiveResult.Unchecked"/>. Empty without a snapshot.</summary>
    public ImmutableArray<string> Unchecked { get; init; } = [];
}

/// <summary>Connects a checked document to the databases and turns it into a snapshot.</summary>
public static partial class SnapshotCompiler
{
    private const int InspectParallelism = 8; // [estimate]
    private const int MaxConditions = 32; // section 2.2

    /// <summary>
    /// Asks each source about each layer, in parallel with a small limit, and checks the document against the answers:
    /// columns in <c>when</c>, <c>filter</c>, <c>key</c> and <c>properties</c>, and the types of the values. A layer that its source
    /// refuses is an error with the text of the source. Errors of several layers come together.
    /// With <paramref name="running"/>, a source that does not answer is no exception: its layers keep their facts from
    /// the running snapshot if their definition did not change, and <see cref="CompileResult.SilentSources"/> names it.
    /// A layer that is unavailable in the running snapshot and did not change may stay so; it stops no other change.
    /// </summary>
    /// <exception cref="MapvoltException">
    /// Without <paramref name="running"/>: <see cref="ErrorKind.SourceUnavailable"/> or <see cref="ErrorKind.Busy"/>, a
    /// source does not answer, or is too busy (statement timeout, full pool). That says nothing about the document, so
    /// the caller can try again later.
    /// </exception>
    /// <exception cref="ArgumentException">The snapshot of <paramref name="running"/> is not the one of its document.</exception>
    public static async ValueTask<CompileResult> CompileAsync(
        ConfigurationDocument document,
        long revision,
        IVectorSources sources,
        IProjection projection,
        CancellationToken ct,
        RunningConfiguration? running = null
    )
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(projection);
        var silence = running is null ? null : new Silence(document.Model, running);

        var model = document.Model;
        var errors = new ErrorList();
        var warnings = new ErrorList();

        var layers = model.Layers;
        var outcomes = new LayerOutcome[layers.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, layers.Length),
            new ParallelOptions { MaxDegreeOfParallelism = InspectParallelism, CancellationToken = ct },
            async (i, token) => outcomes[i] = await CompileLayerAsync(layers[i], sources, silence?.Dead, token)
        );
        var published = Published(projection);
        Connect(projection, layers, outcomes, published, ct);
        var late = new List<LayerError>();
        Fate[] fates = [.. outcomes.Select(o => new Fate(o.Facts, null, null, o.Errors))];
        var silent = silence?.Settle(layers, outcomes, fates, late, warnings) ?? [];
        var offered = CheckCrs(model, warnings); // after the warnings of the sources: the list ends at 100 entries
        var result = Compose(document, revision, projection, published, outcomes, fates, offered, warnings);

        // Mistakes first, "cannot be checked now" last: 100 of them must not hide a real mistake.
        foreach (var error in fates.Where(f => f.Refuses).SelectMany(f => f.Problems).Concat(late))
        {
            errors.Add(error.At, error.Path, error.Message);
        }

        return errors.Count > 0
            ? new CompileResult(null, errors.ToSorted(), result.Warnings) { SilentSources = silent }
            : new CompileResult(result.Snapshot, [], result.Warnings)
            {
                SilentSources = silent,
                Unchecked = result.Unchecked,
            };
    }

    private static Snapshot Assemble(
        ConfigurationDocument document,
        long revision,
        ImmutableArray<string> offered,
        ImmutableArray<Crs> published,
        ImmutableArray<CompiledLayer> inOrder
    ) =>
        new(
            revision,
            document.Digest,
            document.Model.Server with
            {
                Crs = offered,
            },
            published,
            inOrder,
            inOrder.ToFrozenDictionary(layer => layer.Definition.Name, StringComparer.Ordinal)
        )
        {
            Clients = document.Model.Clients.ToFrozenSet(StringComparer.Ordinal),
        };

    /// <summary>Builds the layer. What <c>Build</c> added to its facts is a warning of this document.</summary>
    private static CompiledLayer BuildAndReport(
        LayerModel layer,
        LayerFacts facts,
        LayerExtents extents,
        DefaultStyle.Colours colours,
        ErrorList warnings
    )
    {
        facts = facts.Warnings.IsDefault ? facts with { Warnings = [] } : facts;
        var built = Build(layer, facts, extents.Of(facts), colours);
        foreach (var warning in built.Facts.Warnings.Skip(facts.Warnings.Length))
        {
            warnings.Add(layer.At, $"layers.{layer.Definition.Name}", warning);
        }

        return built;
    }

    private readonly record struct LayerError(Position At, string Path, string Message);

    /// <param name="Failure">The answer of a silent source; null if the source answered or was not asked.</param>
    /// <param name="Skipped">The source was dead before this layer started, so it was not asked.</param>
    /// <param name="Rejected">The facts of a source that answered, but that do not fit the layer.</param>
    private readonly record struct LayerOutcome(
        LayerFacts? Facts,
        List<LayerError> Errors,
        MapvoltException? Failure = null,
        bool Skipped = false,
        LayerFacts? Rejected = null
    )
    {
        /// <summary>What the source said about the table, whether it fits the layer or not.</summary>
        public LayerFacts? Answer => Facts ?? Rejected;
    }

    /// <summary>The systems a map can be drawn in, in the order of the Capabilities. The first one is the default.</summary>
    public static ImmutableArray<string> OfferedCrs { get; } = ["EPSG:3857", "EPSG:4326", "CRS:84"];

    /// <summary>
    /// The entries of <c>server.crs</c> that are offered. They are offered without the entry as well, so it changes
    /// nothing. Every other entry is a warning, not an error: the example of section 1.1 must still load.
    /// </summary>
    private static ImmutableArray<string> CheckCrs(DocumentModel model, ErrorList warnings)
    {
        var offered = ImmutableArray.CreateBuilder<string>();
        for (var i = 0; i < model.Server.Crs.Length; i++)
        {
            var id = model.Server.Crs[i];
            if (OfferedCrs.Contains(id))
            {
                offered.Add(id);
                continue;
            }

            // Package 7 (other coordinate systems) turns this warning back into an error.
            warnings.Add(
                model.CrsPositions[i],
                $"server.crs[{i}]",
                $"server.crs: {id} is not offered. This version draws maps in EPSG:3857, EPSG:4326 and CRS:84."
            );
        }

        return offered.ToImmutable();
    }

    private static async Task<LayerOutcome> CompileLayerAsync(
        LayerModel layer,
        IVectorSources sources,
        DeadSources? dead,
        CancellationToken ct,
        CancellationToken? question = null
    )
    {
        var path = $"layers.{layer.Definition.Name}";
        if (dead?.IsDead(layer.Definition.Source) == true)
        {
            return new LayerOutcome(null, [], Skipped: true);
        }

        LayerFacts facts;
        try
        {
            facts = await InspectAsync(sources.Get(layer.Definition.Source), layer.Definition, ct, question);
        }
        catch (MapvoltException ex) when (dead is not null && ex.Kind is ErrorKind.SourceUnavailable or ErrorKind.Busy)
        {
            // A driver may report a cancel as an error of the connection. That is still a cancel.
            ct.ThrowIfCancellationRequested();
            if (ex.Kind == ErrorKind.SourceUnavailable)
            {
                dead.Died(layer.Definition.Source);
            }

            return new LayerOutcome(null, [], ex);
        }
        catch (MapvoltException ex) when (ex.Kind is not (ErrorKind.SourceUnavailable or ErrorKind.Busy))
        {
            // The text of a MapvoltException may be shown to anyone.
            return new LayerOutcome(null, [new LayerError(layer.At, path, $"{path}: {ex.Message}")]);
        }

        var problems = CheckColumns(layer, facts, path);
        return problems.Count > 0 ? new LayerOutcome(null, problems, Rejected: facts) : new LayerOutcome(facts, []);
    }

    /// <summary>
    /// With a token of its own for the question, the wait ends when <paramref name="ct"/> is cancelled, whatever the
    /// source does. The question then runs on, and its end is observed and dropped: it writes into nothing.
    /// </summary>
    private static async Task<LayerFacts> InspectAsync(
        IVectorSource source,
        LayerDefinition layer,
        CancellationToken ct,
        CancellationToken? question
    )
    {
        if (question is not { } own)
        {
            return await source.InspectAsync(layer, ct);
        }

        var answer = source.InspectAsync(layer, own).AsTask();
        try
        {
            return await answer.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            _ = answer.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            throw;
        }
    }

    // ---- coordinate systems ----

    private static ImmutableArray<Crs> Published(IProjection projection) => [.. OfferedCrs.Select(projection.Resolve)];

    /// <summary>
    /// Gives the system of each table that answered its operations. It changes what becomes of a layer: one without a
    /// way does not fit. So it runs before that is decided, and after all inspections: the projection keeps what it
    /// found for one system at a time, so the layers of one system come together, and the time of a round belongs to
    /// the sources.
    /// </summary>
    private static void Connect(
        IProjection projection,
        ImmutableArray<LayerModel> layers,
        LayerOutcome[] outcomes,
        ImmutableArray<Crs> published,
        CancellationToken ct
    )
    {
        var answered = Enumerable
            .Range(0, layers.Length)
            .Where(i => outcomes[i].Answer is not null)
            .OrderBy(i => outcomes[i].Answer!.Crs.Id, StringComparer.Ordinal);
        foreach (var i in answered)
        {
            ct.ThrowIfCancellationRequested();
            var (outcome, facts) = (outcomes[i], outcomes[i].Answer!);
            try
            {
                var crs = projection.Connect(facts.Crs, LayerExtents.Usable(facts.Extent), published);
                facts = facts with { Crs = crs };
                outcomes[i] = outcome.Facts is null
                    ? outcome with
                    {
                        Rejected = facts,
                    }
                    : outcome with
                    {
                        Facts = facts,
                    };
            }
            catch (MapvoltException ex) when (ex.Kind == ErrorKind.UnknownCrs)
            {
                // What else does not fit is said alone: it was found first, and the operator repairs the same layer.
                var path = $"layers.{layers[i].Definition.Name}";
                outcomes[i] = new LayerOutcome(
                    null,
                    outcome.Errors.Count > 0
                        ? outcome.Errors
                        : [new LayerError(layers[i].At, path, $"{path}: {ex.Message}")]
                );
            }
        }
    }

    // ---- checks against the facts ----

    private static List<LayerError> CheckColumns(LayerModel layer, LayerFacts facts, string path)
    {
        var problems = new List<LayerError>();
        var columns = new Dictionary<string, AttributeColumn>(StringComparer.Ordinal);
        if (!facts.Columns.IsDefault)
        {
            foreach (var column in facts.Columns)
            {
                columns.TryAdd(column.Name, column);
            }
        }

        foreach (var use in layer.Uses)
        {
            if (!columns.TryGetValue(use.Column, out var column))
            {
                var nearest = Display.Nearest(use.Column, columns.Keys);
                var advice =
                    nearest is not null ? $"Did you mean \"{nearest}\"?"
                    : columns.Count == 0 ? "The table has no column that can be used here."
                    : $"Columns: {Display.Join(columns.Keys.Order(StringComparer.Ordinal).Take(20))}{(columns.Count > 20 ? ", ..." : "")}.";
                problems.Add(
                    new LayerError(
                        use.At,
                        use.Path,
                        $"{use.Path}: layer {layer.Definition.Name} (table {layer.Definition.Table}) has no column {Display.Show(use.Column)} that the server may read. {advice}"
                    )
                );
                continue;
            }

            if (use.Kind == UseKind.Compare && Mismatch(column.Type, use.Value!) is { } reason)
            {
                problems.Add(
                    new LayerError(
                        use.ValueAt,
                        use.Path,
                        $"{use.Path}: the value {Display.Show(Text(use.Value!))} does not fit column {Display.Show(column.Name)} of layer {layer.Definition.Name}, which holds {Words(column.Type)}. {reason}"
                    )
                );
            }
        }

        return problems;
    }

    private static string Text(object value) =>
        value switch
        {
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };

    /// <summary>What a column holds, in words for someone who knows the table and not our types.</summary>
    private static string Words(AttributeType type) =>
        type switch
        {
            AttributeType.Boolean => "true or false",
            AttributeType.Int32 or AttributeType.Int64 => "whole numbers",
            AttributeType.Decimal or AttributeType.Double => "numbers",
            AttributeType.Text => "text",
            AttributeType.Date => "dates",
            AttributeType.Time => "times of day",
            AttributeType.LocalDateTime => "dates with a time",
            AttributeType.Instant => "dates with a time and a time zone",
            AttributeType.Duration => "durations",
            AttributeType.Bytes => "binary data",
            AttributeType.Json => "JSON",
            _ => "values of another type",
        };

    /// <summary>
    /// Null when the value can be compared with the column; otherwise what to write instead. This is the check by type
    /// that holds for every source, also on facts kept while a source is silent. A source that answers has already
    /// refused what it cannot build.
    /// </summary>
    private static string? Mismatch(AttributeType type, object value)
    {
        const string DateAdvice = "Write the date as text in quotes, for example \"2024-05-31\".";
        switch (type)
        {
            case AttributeType.Boolean:
                return value is bool ? null : "Write true or false.";
            case AttributeType.Int32:
                return value is long l && l is >= int.MinValue and <= int.MaxValue
                    ? null
                    : "Write a whole number in the range of a 32 bit integer.";
            case AttributeType.Int64:
                return value is long ? null : "Write a whole number.";
            case AttributeType.Decimal or AttributeType.Double:
                return value is long or double ? null : "Write a number.";
            case AttributeType.Text:
                return value is string
                    ? null
                    : "Write text; put numbers and true or false in quotes to compare them as text.";
            case AttributeType.Date:
                return
                    value is string d
                    && DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? null
                    : DateAdvice;
            case AttributeType.Time:
                return
                    value is string t && TimeOnly.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? null
                    : "Write the time as text in quotes, for example \"13:30:00\".";
            case AttributeType.LocalDateTime or AttributeType.Instant:
                return
                    value is string s
                    && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)
                    ? null
                    : "Write the time as text in quotes, for example \"2024-05-31T13:30:00Z\".";
            default:
                return "Columns of this type cannot be compared in a condition. Use a view that turns the column into text or a number.";
        }
    }

    // ---- building ----

    /// <summary>The conditions of the layer, and its styles with indexes into them. A layer without styles gets the default.</summary>
    private static (ImmutableArray<RowFilter> Conditions, ImmutableArray<CompiledStyle> Styles) Bind(
        LayerModel layer,
        GeometryKind? kind,
        DefaultStyle.Colours colours
    )
    {
        var conditions = ImmutableArray.CreateBuilder<RowFilter>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var styles = ImmutableArray.CreateBuilder<CompiledStyle>();
        foreach (var style in layer.Styles)
        {
            var rules = ImmutableArray.CreateBuilder<CompiledRule>(style.Rules.Length);
            foreach (var rule in style.Rules)
            {
                var condition = -1;
                if (rule.When is { } when)
                {
                    var key = Canonical.Filter(when);
                    if (!index.TryGetValue(key, out condition))
                    {
                        condition = conditions.Count;
                        index.Add(key, condition);
                        conditions.Add(when);
                    }
                }

                rules.Add(new CompiledRule(condition, rule.FromScale, rule.ToScale, rule.Fill, rule.Line, rule.Symbol));
            }

            styles.Add(new CompiledStyle(style.Name, style.Opacity, rules.MoveToImmutable()));
        }

        if (styles.Count == 0)
        {
            styles.Add(DefaultStyle.Create(colours.Next(layer.Definition.Name), kind));
        }

        return (conditions.ToImmutable(), styles.ToImmutable());
    }

    private static CompiledLayer Build(
        LayerModel layer,
        LayerFacts facts,
        LayerExtent extent,
        DefaultStyle.Colours colours
    )
    {
        var (conditions, styles) = Bind(layer, facts.OnlyKind, colours);
        if (conditions.Length > MaxConditions && layer.Definition.Overview != OverviewMode.Off)
        {
            var warning = ConditionWarning(layer.Definition.Name, conditions.Length);
            facts = facts with { Warnings = facts.Warnings.IsDefault ? [warning] : facts.Warnings.Add(warning) };
        }

        return new CompiledLayer(
            layer.Definition,
            facts,
            BuildDigest.Of(layer, facts, conditions),
            conditions,
            styles,
            extent
        );
    }

    private static readonly string ConditionAdvice = $" An overview allows {MaxConditions}, so none is built.";

    private static string ConditionWarning(string layer, int count) =>
        $"Layer {layer} has {count} different conditions in `when`.{ConditionAdvice}";

    /// <summary>Facts that came out of an earlier compile of the same document carry its warning. It is made again.</summary>
    private static LayerFacts WithoutConditionWarning(string layer, LayerFacts facts) =>
        facts.Warnings.IsDefault
            ? facts
            : facts with
            {
                Warnings = facts.Warnings.RemoveAll(w =>
                    w.StartsWith($"Layer {layer} has ", StringComparison.Ordinal)
                    && w.EndsWith(ConditionAdvice, StringComparison.Ordinal)
                ),
            };
}
