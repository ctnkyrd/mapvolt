using System.Collections.Concurrent;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms;

/// <summary>
/// Finished documents per snapshot, public address and version. Without <c>public_url</c> a client can invent
/// addresses with its Host header, so only a few are kept; for any other the XML is written again from the same
/// content.
/// </summary>
internal sealed class CapabilitiesCache(Func<Snapshot, Capabilities> build)
{
    /// <summary>16 addresses in both versions.</summary>
    internal const int DocumentLimit = 32;

    private volatile Entry? _entry;

    internal int Count => _entry?.Documents.Count ?? 0;

    /// <summary>See <see cref="Capabilities.IsTemporary"/>.</summary>
    public bool IsTemporary(Snapshot snapshot) => EntryOf(snapshot).Content.IsTemporary;

    public byte[] Get(Snapshot snapshot, string address, WmsVersion version)
    {
        var entry = EntryOf(snapshot);
        if (entry.Documents.TryGetValue((address, version), out var known))
        {
            return known;
        }
        var document = entry.Content.Write(address, version);
        if (entry.Documents.Count < DocumentLimit)
        {
            entry.Documents.TryAdd((address, version), document);
        }
        return document;
    }

    private Entry EntryOf(Snapshot snapshot)
    {
        var entry = _entry;
        if (entry is null || !ReferenceEquals(entry.Snapshot, snapshot))
        {
            // Two requests may build the same content at once. The work is small and the results are equal.
            entry = new Entry(snapshot, build(snapshot));
            _entry = entry;
        }
        return entry;
    }

    private sealed record Entry(Snapshot Snapshot, Capabilities Content)
    {
        public ConcurrentDictionary<(string Address, WmsVersion Version), byte[]> Documents { get; } = new();
    }
}
