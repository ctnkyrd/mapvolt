using System.Collections.Frozen;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// A request finds an away layer by one lookup in names made once per snapshot, never by walking the list. Otherwise the
/// time of an answer would tell a hidden away layer from a missing one, the more so the more layers are away.
/// </summary>
public sealed class AwayLookupTests
{
    private static readonly string[] _names = [.. Enumerable.Range(0, 2_000).Select(i => $"layer{i}")];

    private static Snapshot ManyAway() =>
        Snapshot(null, [.. _names.Select(name => Layer(name))]).Without([.. _names.Skip(1)]);

    [Fact]
    public void Every_away_layer_is_in_the_names_with_the_case_rule_of_the_layers()
    {
        var snapshot = ManyAway();

        var away = FeatureTypes.AwayByName(snapshot);

        Assert.Same(snapshot.Layers.Comparer, away.Comparer);
        Assert.Equal(_names.Length - 1, away.Count);
        Assert.All(snapshot.Unavailable, layer => Assert.Same(layer, away[layer.Definition.Name]));
        Assert.False(away.ContainsKey("LAYER5"));
    }

    /// <summary>The list of the snapshot is not read: what the names do not hold is not found, whatever the list says.</summary>
    [Fact]
    public void A_request_finds_away_layers_only_through_the_names()
    {
        var snapshot = ManyAway();
        var away = FeatureTypes.AwayByName(snapshot);
        var none = FrozenDictionary<string, UnavailableLayer>.Empty;

        Assert.False(FeatureTypes.Find(away, snapshot, "layer1999")!.IsAvailable);
        Assert.False(FeatureTypes.Find(away, snapshot, "mapvolt:layer7")!.IsAvailable);
        Assert.Null(FeatureTypes.Find(none, snapshot, "layer1999"));
        Assert.True(FeatureTypes.Find(none, snapshot, "layer0")!.IsAvailable); // available layers are not away
        Assert.Null(FeatureTypes.Find(away, snapshot, "nosuch"));
    }
}
