using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>One layer of a map with the style chosen for it.</summary>
public sealed record MapLayer(CompiledLayer Layer, CompiledStyle Style);

/// <summary>A map as the protocols ask for it. Layers are listed bottom first, so the last one lies on top.</summary>
public sealed record MapRequest(
    ImmutableArray<MapLayer> Layers,
    MapView View,
    double ScaleDenominator,
    bool Transparent,
    Rgba Background
);
