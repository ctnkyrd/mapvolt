using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// What the Capabilities of one snapshot say. Everything is worked out once, in the constructor. Only the start of the
/// document holds the public address, so only that is written for each request. The types are written once, all of
/// them, and each request gets the shared bytes without those that its client may not take.
/// </summary>
internal sealed class Capabilities
{
    public string Title { get; }
    public int CountDefault { get; }
    public string Namespace { get; }

    /// <summary>Every type of WFS, whoever may take it.</summary>
    public ImmutableArray<FeatureType> Types { get; }

    // The bytes after the head, never changed and never copied, and the places in them (see CapabilitiesWriter.Rest).
    private readonly ReadOnlyMemory<byte> _rest;
    private readonly int[] _places;

    public Capabilities(Snapshot snapshot)
    {
        Title = snapshot.Server.Title;
        CountDefault = snapshot.Server.Limits.PageFeatures;
        Namespace = FeatureTypes.NamespaceOf(snapshot.Server);
        Types = FeatureTypes.Offered(snapshot);
        (_rest, _places) = CapabilitiesWriter.Rest(this);
    }

    /// <param name="address">Public address of the server without a slash at the end.</param>
    public byte[] Head(string address) => CapabilitiesWriter.Head(this, address);

    /// <summary>
    /// The bytes after <see cref="Head"/> for one client: the shared ones without the types that it may not take.
    /// Nothing in them tells that there are others, and nothing of them is kept.
    /// </summary>
    /// <param name="client">Null: nobody, who sees what is public.</param>
    /// <param name="isTemporary">
    /// One of these types cannot be read now. Nobody should keep this document, or the outage would last as long.
    /// </param>
    public List<ReadOnlyMemory<byte>> Rest(string? client, out bool isTemporary)
    {
        List<ReadOnlyMemory<byte>> rest = [];
        isTemporary = false;
        var (next, seen) = (0, 0);
        for (var i = 0; i < Types.Length; i++)
        {
            if (FeatureTypes.IsSeenBy(Types[i].Definition, client))
            {
                isTemporary |= !Types[i].IsAvailable;
                seen++;
                continue;
            }
            if (next < _places[i + 1])
            {
                rest.Add(_rest[next.._places[i + 1]]);
            }
            next = _places[i + 2];
        }
        if (seen == 0)
        {
            // No list at all, as for a server without types: wfs.xsd wants one type or more.
            return [_rest[.._places[0]], _rest[_places[^1]..]];
        }
        rest.Add(_rest[next..]);
        return rest;
    }
}
