using System.Collections.Frozen;
using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

public static partial class SnapshotCompiler
{
    /// <summary>The sources that said <see cref="ErrorKind.SourceUnavailable"/> in this compile. Questions run side by side.</summary>
    private sealed class DeadSources(IEnumerable<SourceDefinition> sources)
    {
        private sealed class Flag
        {
            public volatile bool Dead;
        }

        private readonly Dictionary<string, Flag> _flags = sources.ToDictionary(
            s => s.Name,
            _ => new Flag(),
            StringComparer.Ordinal
        );

        public bool IsDead(string source) => _flags.TryGetValue(source, out var flag) && flag.Dead;

        public void Died(string source)
        {
            if (_flags.TryGetValue(source, out var flag))
            {
                flag.Dead = true;
            }
        }
    }

    /// <summary>
    /// What is shown for a source that failed: the first <see cref="ErrorKind.SourceUnavailable"/> of the document, and
    /// without one the first <see cref="ErrorKind.Busy"/>.
    /// </summary>
    private static Dictionary<string, string> FirstMessages(ImmutableArray<LayerModel> layers, LayerOutcome[] outcomes)
    {
        var first = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kind in new[] { ErrorKind.SourceUnavailable, ErrorKind.Busy })
        {
            for (var i = 0; i < layers.Length; i++)
            {
                if (outcomes[i].Failure is { } failure && failure.Kind == kind)
                {
                    first.TryAdd(layers[i].Definition.Source, failure.Message);
                }
            }
        }

        return first;
    }

    private static string SourceWarning(string source, int kept, int unavailable, string message)
    {
        var keeps =
            kept == 1
                ? "1 layer keeps what is known about its table."
                : $"{kept:N0} layers keep what is known about their tables.";
        var off = unavailable == 1 ? "1 layer is unavailable." : $"{unavailable:N0} layers are unavailable.";
        return $"sources.{source}: {(kept > 0 ? keeps + " " : "")}{(unavailable > 0 ? off + " " : "")}{message}";
    }

    /// <summary>
    /// What one compile with a running configuration knows about sources that do not answer. It belongs to this
    /// compile: up to <see cref="InspectParallelism"/> inspections read and set it at once.
    /// </summary>
    private sealed class Silence
    {
        private readonly DocumentModel _model;
        private readonly RunningConfiguration _running;
        private readonly Dictionary<string, string> _oldSources;
        private readonly Dictionary<string, LayerModel> _oldLayers;
        private readonly Dictionary<string, UnavailableLayer> _oldUnavailable;

        public Silence(DocumentModel model, RunningConfiguration running)
        {
            if (running.Snapshot.Digest != running.Document.Digest)
            {
                throw new ArgumentException(
                    $"The snapshot (digest {running.Snapshot.Digest}) was not compiled from the document (digest {running.Document.Digest}), "
                        + "so its facts would belong to another document. Pass the document and the snapshot that run now.",
                    nameof(running)
                );
            }

            _model = model;
            _running = running;
            Dead = new DeadSources(model.Sources);
            var old = running.Document.Model;
            _oldSources = old.Sources.ToDictionary(s => s.Name, Canonical.Source, StringComparer.Ordinal);
            _oldLayers = old.Layers.ToDictionary(l => l.Definition.Name, StringComparer.Ordinal);
            _oldUnavailable = running.Snapshot.Unavailable.ToDictionary(l => l.Definition.Name, StringComparer.Ordinal);
        }

        public DeadSources Dead { get; }

        /// <summary>
        /// Decides about each layer that a silent source did not inspect, and about each one that is unavailable already
        /// and does not fit its table: old facts, unavailable as before, or an error. One warning for each silent source.
        /// Runs after all inspections, so the order of the document decides every text.
        /// </summary>
        /// <returns>The silent sources, in the order of the document.</returns>
        public ImmutableArray<string> Settle(
            ImmutableArray<LayerModel> layers,
            LayerOutcome[] outcomes,
            Fate[] fates,
            List<LayerError> late,
            ErrorList warnings
        )
        {
            var first = FirstMessages(layers, outcomes);
            var kept = new Dictionary<string, int>(StringComparer.Ordinal);
            var off = new Dictionary<string, int>(StringComparer.Ordinal);
            var refused = new HashSet<int>();

            for (var i = 0; i < layers.Length; i++)
            {
                var (layer, outcome) = (layers[i], outcomes[i]);
                if (outcome.Facts is not null)
                {
                    continue;
                }

                var source = layer.Definition.Source;
                var path = $"layers.{layer.Definition.Name}";
                if (!IsSilent(outcome))
                {
                    if (Unavailable(layer) is { } before)
                    {
                        fates[i] = new Fate(null, outcome.Rejected, DoesNotFit, outcome.Errors, before.Extent);
                    }

                    continue;
                }

                kept.TryAdd(source, 0);
                off.TryAdd(source, 0);
                if (OldFacts(layer) is { } facts)
                {
                    kept[source]++;
                    var problems = CheckColumns(layer, facts, path);
                    fates[i] = new Fate(problems.Count > 0 ? null : facts, null, null, problems);
                }
                else if (Unavailable(layer) is { } before)
                {
                    off[source]++;
                    var still = new LayerError(
                        layer.At,
                        path,
                        $"{path}: this layer stays unavailable until its table can be checked."
                    );
                    fates[i] = new Fate(null, null, CannotBeRead(source), [still], before.Extent);
                }
                else
                {
                    var message =
                        $"{path}: this layer is new or changed, and its table cannot be checked now. {outcome.Failure?.Message ?? first[source]}";
                    late.Add(new LayerError(layer.At, path, message));
                    refused.Add(i);
                }
            }

            // Before the warnings of the layers: the list ends at 100 entries.
            var silent = ImmutableArray.CreateBuilder<string>();
            var lines = new List<SourceLines>();
            for (var s = 0; s < _model.Sources.Length; s++)
            {
                var name = _model.Sources[s].Name;
                if (!kept.TryGetValue(name, out var keeps))
                {
                    continue;
                }

                silent.Add(name);
                if (keeps + off[name] > 0)
                {
                    var text = LinesOf(
                        name,
                        keeps,
                        off[name],
                        first[name],
                        layers,
                        outcomes,
                        i => !refused.Contains(i),
                        isTriedAgain: false // a refused document is not tried again
                    );
                    lines.Add(new SourceLines(_model.SourcePositions[s], name, text));
                }
            }

            AddSourceLines(lines, warnings);

            return silent.ToImmutable();
        }

        /// <summary>The facts of the running snapshot for a layer that did not change. Null if there are none.</summary>
        private LayerFacts? OldFacts(LayerModel layer) =>
            Unchanged(layer) is not null
            && _running.Snapshot.Layers.TryGetValue(layer.Definition.Name, out var compiled)
                ? WithoutConditionWarning(layer.Definition.Name, compiled.Facts)
                : null;

        /// <summary>
        /// The layer as it is unavailable now, if it did not change. A condition on a column or value that the running
        /// layer does not use is a change here, because there are no facts to check it against.
        /// </summary>
        private UnavailableLayer? Unavailable(LayerModel layer)
        {
            if (
                !_oldUnavailable.TryGetValue(layer.Definition.Name, out var unavailable)
                || Unchanged(layer) is not { } old
            )
            {
                return null;
            }

            var known = old.Uses.Select(use => (use.Column, use.Kind, use.Value)).ToHashSet();
            return layer.Uses.All(use => known.Contains((use.Column, use.Kind, use.Value))) ? unavailable : null;
        }

        /// <summary>
        /// The running layer, if the new one asks its source the same question. Null if it is new or changed.
        /// </summary>
        private LayerModel? Unchanged(LayerModel layer)
        {
            var d = layer.Definition;
            return
                _oldLayers.TryGetValue(d.Name, out var old)
                && _oldSources.TryGetValue(d.Source, out var oldSource)
                && _model.Sources.FirstOrDefault(s => s.Name == d.Source) is { } source
                && Canonical.Source(source) == oldSource
                && Question(d) == Question(old.Definition)
                ? old
                : null;
        }

        /// <summary>
        /// The canonical text of a layer without the keys that are known not to matter for the facts (title, abstract,
        /// services, refresh, overview, finest level, access). A key counts as changed if <c>Canonical.Layer</c> writes it, so a
        /// new key that <c>Canonical.Layer</c> does not write would be missed; tests check that it writes every property.
        /// Style conditions are not part of it: under a silent source they are checked against the old facts, and by the
        /// source when it answers.
        /// </summary>
        private static string Question(LayerDefinition d) =>
            Canonical.Layer(
                d with
                {
                    Title = "",
                    Abstract = "",
                    Services = LayerServices.None,
                    Refresh = null,
                    Overview = OverviewMode.Auto,
                    FinestLevel = null,
                    Access = FrozenDictionary<string, LayerRights>.Empty,
                },
                []
            );
    }
}
