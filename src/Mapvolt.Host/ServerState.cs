using System.Collections.Concurrent;
using Mapvolt.Core;

namespace Mapvolt.Host;

/// <summary>
/// The active snapshot and which sources are down. Swapping the snapshot is one reference assignment, so a request
/// sees either the old or the new one, never a mixture.
/// </summary>
internal sealed class ServerState : ISnapshotProvider
{
    private readonly ConcurrentDictionary<string, byte> _down = new(StringComparer.Ordinal);
    private Snapshot? _snapshot;

    public Snapshot? Current => Volatile.Read(ref _snapshot);

    /// <summary>The port is open and the active snapshot is loaded, also when it has no layers.</summary>
    public bool IsReady => Current is not null;

    /// <summary>Names from the document of the sources that did not answer at their last use, in order.</summary>
    public string[] DownSources => _down.IsEmpty ? [] : [.. _down.Keys.Order(StringComparer.Ordinal)];

    /// <summary>How many layers of the document cannot be drawn now.</summary>
    public int UnavailableLayers => Current?.Unavailable.Length ?? 0;

    /// <summary>The file of keys, when <c>MAPVOLT_KEYS</c> names one. A fault of it makes the server degraded.</summary>
    public KeyFile? Keys { get; set; }

    public bool IsDegraded => !_down.IsEmpty || UnavailableLayers > 0 || Keys?.Problem is not null;

    public string Status =>
        !IsReady ? "starting"
        : IsDegraded ? "degraded"
        : "ready";

    public void Activate(Snapshot snapshot) => Volatile.Write(ref _snapshot, snapshot);

    public void SourceFailed(string name) => _down[name] = 0;

    public void SourceWorked(string name)
    {
        if (!_down.IsEmpty)
        {
            _down.TryRemove(name, out _);
        }
    }
}
