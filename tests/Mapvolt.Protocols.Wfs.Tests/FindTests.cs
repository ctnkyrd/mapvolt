using System.Collections.Immutable;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// From a name to a layer. DescribeFeatureType shows the same over HTTP. The design fixes the name: a later check of
/// rights has this one place.
/// </summary>
public sealed class FindTests
{
    [Fact]
    public void Every_offered_layer_is_found_with_and_without_the_prefix()
    {
        foreach (var name in Offered)
        {
            Assert.Equal(name, FeatureTypes.Find(Full(), name)?.Definition.Name);
            Assert.Equal(name, FeatureTypes.Find(Full(), $"mapvolt:{name}")?.Definition.Name);
        }
    }

    /// <summary>
    /// Null is the only answer, so nobody learns from it whether a layer exists. Names are exact: what is not in the
    /// Capabilities letter by letter is not there.
    /// </summary>
    [Theory]
    [InlineData("nothing")] // unknown
    [InlineData("rivers")] // for WMS only
    [InlineData("notes")] // has no key
    [InlineData("Parcels")]
    [InlineData("PARCELS")]
    [InlineData("parcels ")]
    [InlineData("parcel")]
    [InlineData("parcels,roads")]
    [InlineData("")]
    public void Everything_else_is_not_found_in_the_same_way(string name)
    {
        Assert.Null(FeatureTypes.Find(Full(), name));
        Assert.Null(FeatureTypes.Find(Full(), $"mapvolt:{name}"));
    }

    [Theory]
    [InlineData("MAPVOLT:parcels")]
    [InlineData("Mapvolt:parcels")]
    [InlineData("other:parcels")]
    [InlineData(":parcels")]
    [InlineData("mapvolt:mapvolt:parcels")]
    [InlineData("mapvolt: parcels")]
    [InlineData("mapvoltparcels")]
    [InlineData("urn:mapvolt:features:parcels")]
    public void Another_prefix_is_not_found(string name) => Assert.Null(FeatureTypes.Find(Full(), name));

    /// <summary>It exists and can come back. The operation says that it cannot be read now, not that it is unknown.</summary>
    [Fact]
    public void A_layer_that_cannot_be_read_now_is_found()
    {
        var off = Full().Without(["parcels", "rivers"], extentKnown: false);

        foreach (var name in new[] { "parcels", "mapvolt:parcels" })
        {
            var found = FeatureTypes.Find(off, name);
            Assert.Equal(("parcels", false), (found?.Definition.Name, found?.IsAvailable));
        }
        Assert.True(FeatureTypes.Find(off, "roads")?.IsAvailable);
        Assert.Null(FeatureTypes.Find(off, "rivers")); // for WMS only, also during an outage
    }

    /// <summary>What can be found is what is listed: one way in, one list.</summary>
    [Fact]
    public void The_list_and_the_lookup_agree()
    {
        var off = Full().Without(["parcels", "rivers"]);
        // The system of a lost layer is a guess, and it must be the same guess.
        var guessed = off with
        {
            Unavailable = [.. off.Unavailable.Select(l => l with { Definition = l.Definition with { Srid = 3857 } })],
        };
        foreach (
            var snapshot in new[]
            {
                Full(),
                Full().Without(["ponds", "parcels", "roads"]),
                guessed,
                Snapshot(null, Layer("extent_unknown")),
                Snapshot(null),
            }
        )
        {
            ImmutableArray<FeatureType> visible = FeatureTypes.Visible(snapshot);
            foreach (var type in visible)
            {
                var found = FeatureTypes.Find(snapshot, FeatureTypes.QualifiedName(type))!;
                Assert.Equal(
                    (type.Definition, type.Layer, type.CrsId, type.Geographic),
                    (found.Definition, found.Layer, found.CrsId, found.Geographic)
                );
            }
            var all = snapshot
                .InOrder.Select(layer => layer.Definition.Name)
                .Concat(snapshot.Unavailable.Select(layer => layer.Definition.Name));
            Assert.Equal(visible.Length, all.Count(name => FeatureTypes.Find(snapshot, name) is not null));
        }
    }
}
