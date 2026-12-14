using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// What the Capabilities of one snapshot say. Everything is worked out once, in the constructor. Only the start of the
/// document holds the public address, so only that is written for each request. The layers come only from
/// <see cref="FeatureTypes.Visible"/>.
/// </summary>
internal sealed class Capabilities
{
    public string Title { get; }
    public int CountDefault { get; }
    public string Namespace { get; }
    public ImmutableArray<FeatureType> Types { get; }

    /// <summary>A layer cannot be read now. Nobody should keep this document, or the outage would last as long.</summary>
    public bool IsTemporary { get; }

    /// <summary>The bytes after <see cref="Head"/>. Never changed and never copied: they go to the response as they are.</summary>
    public ReadOnlyMemory<byte> Rest { get; }

    public Capabilities(Snapshot snapshot)
    {
        Title = snapshot.Server.Title;
        CountDefault = snapshot.Server.Limits.PageFeatures;
        Namespace = FeatureTypes.NamespaceOf(snapshot.Server);
        Types = FeatureTypes.Visible(snapshot);
        IsTemporary = Types.Any(type => !type.IsAvailable);
        Rest = CapabilitiesWriter.Rest(this);
    }

    /// <param name="address">Public address of the server without a slash at the end.</param>
    public byte[] Head(string address) => CapabilitiesWriter.Head(this, address);
}
