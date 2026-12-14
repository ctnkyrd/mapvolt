using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms;

/// <summary>What the Capabilities show of a layer, whether it can be drawn now or not.</summary>
internal sealed record OfferedLayer(
    LayerDefinition Definition,
    ImmutableArray<CompiledStyle> Styles,
    LayerExtent Extent
);

/// <summary>
/// What the Capabilities of one snapshot say, in every version. Everything but the public address is worked out
/// once, in the constructor. Boxes are east first here; the writer of each version puts them in its own order.
/// Only the start of a document holds the address. It is written for each request. The rest is written once per
/// version, at its first use, and shared by all requests.
/// </summary>
internal sealed class Capabilities
{
    public string Title { get; }
    public int PictureSide { get; }
    public ImmutableArray<Crs> Crs { get; }
    public LayerExtent Root { get; }

    /// <summary>
    /// The layers of WMS in the order of the configuration document, also those that cannot be drawn now: a client
    /// keeps the document longer than an outage lasts, and may give up a layer that it does not find.
    /// </summary>
    public ImmutableArray<OfferedLayer> Layers { get; }

    /// <summary>
    /// A layer cannot be drawn now, so nobody should keep this document. An unknown extent does not count: it stays
    /// unknown until the server inspects the layer again.
    /// </summary>
    public bool IsTemporary { get; }

    private readonly Lock _writing = new();
    private StrongBox<ReadOnlyMemory<byte>>? _rest130;
    private StrongBox<ReadOnlyMemory<byte>>? _rest111;

    public Capabilities(Snapshot snapshot, int pictureSide)
    {
        Title = snapshot.Server.Title;
        PictureSide = pictureSide;
        Crs = snapshot.PublishedCrs;

        // A layer that can be drawn has no number. It takes the next place that no unavailable layer has.
        var offered = new List<(LayerDefinition Definition, ImmutableArray<CompiledStyle> Styles, LayerExtent? Extent)>(
            snapshot.InOrder.Select(layer => (layer.Definition, layer.Styles, (LayerExtent?)layer.Extent))
        );
        foreach (var layer in snapshot.Unavailable)
        {
            offered.Insert(layer.Index, (layer.Definition, layer.Styles, layer.Extent));
        }
        offered.RemoveAll(layer => !IsWms(layer.Definition));

        var everywhere = WmsExtents.Around([], Crs);
        Layers =
        [
            .. offered.Select(layer => new OfferedLayer(
                layer.Definition,
                layer.Styles,
                layer.Extent is { } extent ? WmsExtents.WithArea(extent) : everywhere
            )),
        ];
        // A layer whose extent nobody can ask for now must not make "zoom to all" show the world.
        Root = WmsExtents.Around([.. Layers.Where((_, i) => offered[i].Extent is not null).Select(l => l.Extent)], Crs);
        IsTemporary = snapshot.Unavailable.Any(layer => IsWms(layer.Definition));
    }

    private static bool IsWms(LayerDefinition layer) => layer.Services.HasFlag(LayerServices.Wms);

    /// <param name="address">Public address of the server without a slash at the end.</param>
    public byte[] Head(string address, WmsVersion version) =>
        version == WmsVersion.V130 ? Capabilities130.Head(this, address) : Capabilities111.Head(this, address);

    /// <summary>The bytes after <see cref="Head"/>. Never changed and never copied: they go to the response as they are.</summary>
    public ReadOnlyMemory<byte> Rest(WmsVersion version) =>
        version == WmsVersion.V130
            ? Once(ref _rest130, Capabilities130.Rest)
            : Once(ref _rest111, Capabilities111.Rest);

    /// <summary>Not <see cref="Lazy{T}"/>: it would keep an exception, such as too little memory, for all later requests.</summary>
    private ReadOnlyMemory<byte> Once(
        ref StrongBox<ReadOnlyMemory<byte>>? place,
        Func<Capabilities, ReadOnlyMemory<byte>> write
    )
    {
        if (Volatile.Read(ref place) is { } known)
        {
            return known.Value;
        }
        lock (_writing)
        {
            if (place is null)
            {
                Volatile.Write(ref place, new(write(this)));
            }
            return place!.Value;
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
