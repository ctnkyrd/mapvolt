using System.Collections.Concurrent;
using System.Collections.Frozen;
using Mapvolt.Config;
using Mapvolt.Core;

namespace Mapvolt.Host;

/// <summary>What is known about one source.</summary>
internal enum SourceState
{
    Answers,

    /// <summary>A request got no answer, and the loop is asking.</summary>
    InDoubt,

    /// <summary>It does not answer.</summary>
    Silent,

    /// <summary>The database answers, but no use of the source has succeeded: it sends errors only.</summary>
    Failing,
}

/// <summary>
/// The snapshot of one configuration and which of its sources are down. Swapping the snapshot is one reference assignment, so a request
/// sees either the old or the new one, never a mixture.
/// </summary>
/// <remarks>
/// Each source is working, doubtful or refused. A map can only raise a doubt. Only a question of the loop that fails
/// after a doubt refuses the source, and any answer ends a doubt or a refusal at once.
/// </remarks>
internal sealed class ServerState : ISnapshotProvider
{
    private enum Condition
    {
        Working,
        Doubtful,
        Refused,
    }

    private sealed class Watch
    {
        public Condition Condition;

        /// <summary>When it stopped working.</summary>
        public DateTimeOffset Since;

        /// <summary>An answer came since the last question began.</summary>
        public bool Answered;
    }

    private readonly ConcurrentDictionary<string, DateTimeOffset> _down = new(StringComparer.Ordinal); // since when
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Watch> _watched = new(StringComparer.Ordinal);
    private readonly List<string> _stale = []; // layers to inspect again, in order of first arrival
    private readonly HashSet<string> _staleSet = new(StringComparer.Ordinal); // the same names, for the lookup
    private TaskCompletionSource _doubt = NewDoubt();
    private FrozenSet<string> _refused = FrozenSet<string>.Empty; // copied on each change, read without the lock
    private FrozenSet<string> _unsettled = FrozenSet<string>.Empty; // sources that are not working, same rules
    private Snapshot? _snapshot;
    private volatile bool _closed;

    public Snapshot? Current => Volatile.Read(ref _snapshot);

    /// <summary>Of the stored revision that the document of this configuration is. Null: it is none.</summary>
    public RevisionFacts? Facts { get; set; } // set once, before anybody can read it

    /// <summary>The connections of its configuration are closed or about to be: no read may begin.</summary>
    public bool IsClosed => _closed;

    /// <summary>Called before the connections are closed.</summary>
    public void Close() => _closed = true;

    /// <summary>The port is open and the active snapshot is loaded, also when it has no layers.</summary>
    public bool IsReady => Current is not null;

    /// <summary>
    /// Names from the document of the sources that did not answer at their last use, and of the refused ones, in order.
    /// </summary>
    public string[] DownSources
    {
        get
        {
            var refused = Volatile.Read(ref _refused);
            return _down.IsEmpty && refused.Count == 0
                ? []
                : [.. _down.Keys.Concat(refused).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// The state of one source, and for <see cref="SourceState.Silent"/> and <see cref="SourceState.Failing"/> the time
    /// since which it holds.
    /// </summary>
    public (SourceState State, DateTimeOffset? Since) SourceNow(string source)
    {
        lock (_gate)
        {
            var isDown = _down.TryGetValue(source, out var failed);
            if (!_watched.TryGetValue(source, out var watch) || watch.Condition == Condition.Working)
            {
                // A database that answers with an error keeps the source working, and down.
                return isDown ? (SourceState.Failing, failed) : (SourceState.Answers, null);
            }
            return watch.Condition == Condition.Refused || isDown
                ? (SourceState.Silent, watch.Since)
                : (SourceState.InDoubt, null);
        }
    }

    /// <summary>How many layers of the document cannot be drawn now, also those of a refused source.</summary>
    public int UnavailableLayers
    {
        get
        {
            if (Current is not { } snapshot)
            {
                return 0;
            }
            var refused = Volatile.Read(ref _refused);
            return refused.Count == 0
                ? snapshot.Unavailable.Length
                : snapshot.Unavailable.Length
                    + snapshot.Layers.Values.Count(l => refused.Contains(l.Definition.Source));
        }
    }

    /// <summary>The file of keys, when <c>MAPVOLT_KEYS</c> names one. A fault of it makes the server degraded.</summary>
    public KeyFile? Keys { get; set; }

    public bool IsDegraded =>
        !_down.IsEmpty || Volatile.Read(ref _refused).Count > 0 || UnavailableLayers > 0 || Keys?.Problem is not null;

    /// <summary>The active revision cannot be read, until a rollback or a restart.</summary>
    public bool IsUnreadable { get; private set; }

    /// <summary>Called before the port opens.</summary>
    public void MarkUnreadable() => IsUnreadable = true;

    public string Status =>
        IsUnreadable ? "unreadable"
        : !IsReady ? "starting"
        : IsDegraded ? "degraded"
        : "ready";

    /// <exception cref="InvalidOperationException">A layer names, in its <c>access</c>, a client that the snapshot lacks.</exception>
    public void Activate(Snapshot snapshot)
    {
        foreach (
            var layer in snapshot
                .InOrder.Select(l => l.Definition)
                .Concat(snapshot.Unavailable.Select(l => l.Definition))
        )
        {
            // A name that is not a client would give nobody the right, or, worse, whoever later gets that name.
            var stranger = layer.Access.Keys.FirstOrDefault(name =>
                name != LayerDefinition.Public && !snapshot.Clients.Contains(name)
            );
            if (stranger is not null)
            {
                throw new InvalidOperationException(
                    $"Layer {layer.Name} gives rights to '{stranger}' in its access, but the clients of this configuration are "
                        + $"{(snapshot.Clients.Count == 0 ? "none" : string.Join(", ", snapshot.Clients.Order(StringComparer.Ordinal)))}. "
                        + $"Add the client '{stranger}' or remove it from access; the public name is 'public' in lower case."
                );
            }
        }
        Volatile.Write(ref _snapshot, snapshot);
    }

    public void SourceFailed(string name) => _down.TryAdd(name, DateTimeOffset.UtcNow);

    public void SourceWorked(string name)
    {
        if (!_down.IsEmpty)
        {
            _down.TryRemove(name, out _);
        }
    }

    /// <summary>True while the maps of this source are refused at once. One volatile read, no allocation.</summary>
    public bool IsRefused(string source)
    {
        var refused = Volatile.Read(ref _refused);
        return refused.Count != 0 && refused.Contains(source);
    }

    /// <summary>
    /// A doubt: a read or an inspection of this source ended without an answer. It wakes
    /// <see cref="UntilDoubtAsync"/> when the source was working.
    /// </summary>
    public void SourceSilent(string source)
    {
        lock (_gate)
        {
            var watch = WatchOf(source);
            if (watch.Condition != Condition.Working)
            {
                return;
            }
            watch.Condition = Condition.Doubtful;
            watch.Since = DateTimeOffset.UtcNow;
            Settle();
            _doubt.TrySetResult();
            _doubt = NewDoubt();
        }
    }

    /// <summary>
    /// A read found that the table of this layer no longer fits its facts. The name is kept for the loop and wakes it,
    /// unless the active snapshot does not draw the layer: then the loop has nothing to inspect.
    /// </summary>
    public void LayerStale(string layer)
    {
        if (Current is not { } snapshot || !snapshot.Layers.ContainsKey(layer))
        {
            return;
        }
        lock (_gate)
        {
            if (!_staleSet.Add(layer))
            {
                return; // already pending, and the loop is awake or will find it
            }
            _stale.Add(layer);
            _doubt.TrySetResult();
            _doubt = NewDoubt();
        }
    }

    /// <summary>The layers named by <see cref="LayerStale"/> since the last call, each once, first arrival first.</summary>
    public string[] TakeStaleLayers()
    {
        lock (_gate)
        {
            if (_stale.Count == 0)
            {
                return [];
            }
            var names = _stale.ToArray();
            _stale.Clear();
            _staleSet.Clear();
            return names;
        }
    }

    /// <summary>This source answered. It works again, and a refusal ends.</summary>
    public void SourceAnswered(string source)
    {
        if (!Volatile.Read(ref _unsettled).Contains(source))
        {
            return; // this source works: there is nothing to end, and an answer is only noted for a question
        }
        lock (_gate)
        {
            var watch = WatchOf(source);
            watch.Answered = true;
            if (watch.Condition != Condition.Working)
            {
                watch.Condition = Condition.Working;
                Settle();
                if (_down.ContainsKey(source))
                {
                    _down[source] = DateTimeOffset.UtcNow; // errors that it still sends count from this answer
                }
            }
        }
    }

    /// <summary>
    /// A question to this source begins. False: the source works, so there is nothing to ask. Otherwise an answer that
    /// comes from now on is noted for <see cref="Refuse"/>.
    /// </summary>
    public bool BeginQuestion(string source)
    {
        lock (_gate)
        {
            if (!_watched.TryGetValue(source, out var watch) || watch.Condition == Condition.Working)
            {
                return false;
            }
            watch.Answered = false;
            return true;
        }
    }

    /// <summary>A question failed. False: the source works, or an answer came since the question began.</summary>
    public bool Refuse(string source)
    {
        lock (_gate)
        {
            if (!_watched.TryGetValue(source, out var watch) || watch.Condition == Condition.Working || watch.Answered)
            {
                return false;
            }
            if (watch.Condition != Condition.Refused)
            {
                watch.Condition = Condition.Refused;
                Settle();
            }
            return true;
        }
    }

    /// <summary>
    /// True if no doubt or refusal stands against this source. A source that is not known works.
    /// </summary>
    public bool Works(string source)
    {
        lock (_gate)
        {
            return !_watched.TryGetValue(source, out var watch) || watch.Condition == Condition.Working;
        }
    }

    /// <summary>
    /// Ends at once while a source is doubtful or a layer waits to be inspected again, otherwise when a source turns from
    /// working to doubtful or a layer turns stale. A refused source does not wake it. Each token ends only its own wait.
    /// </summary>
    public Task UntilDoubtAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return _stale.Count > 0 || _watched.Values.Any(w => w.Condition == Condition.Doubtful)
                ? ct.IsCancellationRequested
                    ? Task.FromCanceled(ct)
                    : Task.CompletedTask
                : _doubt.Task.WaitAsync(ct);
        }
    }

    private static TaskCompletionSource NewDoubt() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Watch WatchOf(string source)
    {
        if (!_watched.TryGetValue(source, out var watch))
        {
            _watched[source] = watch = new Watch();
        }
        return watch;
    }

    /// <summary>After each change, under the lock: what the reads without a lock see.</summary>
    private void Settle()
    {
        string[] refused = [.. _watched.Where(w => w.Value.Condition == Condition.Refused).Select(w => w.Key)];
        if (refused.Length != _refused.Count || refused.Any(name => !_refused.Contains(name)))
        {
            Volatile.Write(ref _refused, refused.ToFrozenSet(StringComparer.Ordinal));
        }
        Volatile.Write(
            ref _unsettled,
            _watched
                .Where(w => w.Value.Condition != Condition.Working)
                .Select(w => w.Key)
                .ToFrozenSet(StringComparer.Ordinal)
        );
    }
}
