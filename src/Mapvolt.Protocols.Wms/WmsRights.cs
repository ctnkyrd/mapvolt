using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms;

/// <summary>The one rule for which layers the WMS has, for maps and for Capabilities.</summary>
internal static class WmsRights
{
    /// <param name="client">Null: nobody, who sees what is public.</param>
    public static bool IsSeenBy(this LayerDefinition layer, string? client) =>
        layer.Services.HasFlag(LayerServices.Wms) && layer.RightsOf(client).HasFlag(LayerRights.Map);

    /// <summary>From the definitions, so an outage does not make a public service ask for keys.</summary>
    public static bool HasPublicLayer(this Snapshot snapshot) =>
        snapshot.InOrder.Any(layer => layer.Definition.IsSeenBy(null))
        || snapshot.Unavailable.Any(layer => layer.Definition.IsSeenBy(null));
}
