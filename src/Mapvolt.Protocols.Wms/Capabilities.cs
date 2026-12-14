using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms;

/// <summary>What the Capabilities show of a layer, whether it can be drawn now or not.</summary>
/// <param name="Extent">The area of use of each CRS if it is not known.</param>
internal sealed record OfferedLayer(
    LayerDefinition Definition,
    ImmutableArray<CompiledStyle> Styles,
    LayerExtent Extent,
    bool IsExtentKnown,
    bool IsLost
);

/// <summary>All layers in one version, one after the other, and behind them the end of the document.</summary>
/// <param name="Places">Where each layer starts in the bytes, and last where the end of the document starts.</param>
internal sealed record SharedLayers(ReadOnlyMemory<byte> Bytes, ImmutableArray<int> Places);

/// <summary>
/// What the Capabilities of one snapshot say, in every version. Boxes are east first here; the writer of each version
/// puts them in its own order. Only the start of a document holds the address and the box around all layers that the
/// client sees. It is written for each request. The layers are written once per version, at their first use, and shared
/// by all requests.
/// </summary>
internal sealed class Capabilities
{
    public string Title { get; }
    public int PictureSide { get; }
    public ImmutableArray<Crs> Crs { get; }

    /// <summary>
    /// The layers of WMS in the order of the configuration document, also those that cannot be drawn now: a client
    /// keeps the document longer than an outage lasts, and may give up a layer that it does not find.
    /// </summary>
    public ImmutableArray<OfferedLayer> Layers { get; }

    private readonly Lock _writing = new();
    private SharedLayers? _layers130;
    private SharedLayers? _layers111;

    public Capabilities(Snapshot snapshot, int pictureSide)
    {
        Title = snapshot.Server.Title;
        PictureSide = pictureSide;
        Crs = snapshot.PublishedCrs;

        // A layer that can be drawn has no number. It takes the next place that no unavailable layer has.
        var everywhere = WmsExtents.Around([], Crs);
        OfferedLayer Offer(
            LayerDefinition definition,
            ImmutableArray<CompiledStyle> styles,
            LayerExtent? extent,
            bool lost
        ) =>
            new(
                definition,
                styles,
                extent is null ? everywhere : WmsExtents.WithArea(extent),
                extent is not null,
                lost
            );

        var offered = snapshot.InOrder.Select(l => Offer(l.Definition, l.Styles, l.Extent, lost: false)).ToList();
        foreach (var layer in snapshot.Unavailable)
        {
            offered.Insert(layer.Index, Offer(layer.Definition, layer.Styles, layer.Extent, lost: true));
        }
        Layers = [.. offered.Where(layer => layer.Definition.Services.HasFlag(LayerServices.Wms))];
    }

    /// <summary>
    /// The document for one client, in pieces: a start of its own, and the shared bytes without the layers that it may
    /// not see. Nothing in it tells that there are others, and nothing of it is kept.
    /// </summary>
    /// <param name="address">Public address of the server without a slash at the end.</param>
    /// <param name="isTemporary">
    /// One of these layers cannot be drawn now, so nobody should keep this document. An unknown extent does not count:
    /// it stays unknown until the server inspects the layer again.
    /// </param>
    public List<ReadOnlyMemory<byte>> Write(string address, WmsVersion version, string? client, out bool isTemporary)
    {
        var (bytes, places) =
            version == WmsVersion.V130
                ? Once(ref _layers130, Capabilities130.Layers)
                : Once(ref _layers111, Capabilities111.Layers);
        // A layer whose extent nobody can ask for now must not make "zoom to all" show the world.
        var known = Layers.Where(layer => layer.IsExtentKnown && layer.Definition.IsSeenBy(client));
        var root = WmsExtents.Around(known.Select(layer => layer.Extent), Crs);
        List<ReadOnlyMemory<byte>> document =
        [
            version == WmsVersion.V130
                ? Capabilities130.Head(this, address, root)
                : Capabilities111.Head(this, address, root),
        ];
        isTemporary = false;
        var next = places[0];
        for (var i = 0; i < Layers.Length; i++)
        {
            if (Layers[i].Definition.IsSeenBy(client))
            {
                isTemporary |= Layers[i].IsLost;
                continue;
            }
            if (next < places[i])
            {
                document.Add(bytes[next..places[i]]);
            }
            next = places[i + 1];
        }
        document.Add(bytes[next..]);
        return document;
    }

    /// <summary>Not <see cref="Lazy{T}"/>: it would keep an exception, such as too little memory, for all later requests.</summary>
    private SharedLayers Once(ref SharedLayers? place, Func<Capabilities, SharedLayers> write)
    {
        if (Volatile.Read(ref place) is { } known)
        {
            return known;
        }
        lock (_writing)
        {
            if (place is null)
            {
                Volatile.Write(ref place, write(this));
            }
            return place!;
        }
    }

    /// <summary>
    /// Both versions have one range per layer, not per style. It is the smallest range around all rules of all
    /// styles, so a client never leaves out a map that would show something. One rule without a limit opens it.
    /// In 1.3.0 the minimum is included, the maximum excluded (OGC 06-042, 7.2.4.6.9), as in our rules.
    /// </summary>
    internal static (double From, double To) ScaleRange(ImmutableArray<CompiledStyle> styles)
    {
        var (from, to) = (double.PositiveInfinity, 0.0);
        foreach (var rule in styles.SelectMany(style => style.Rules))
        {
            from = Math.Min(from, rule.FromScale);
            to = Math.Max(to, rule.ToScale);
        }
        return from < to ? (from, to) : (0, double.PositiveInfinity);
    }
}
