using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Projection.Tests;

public sealed class ConnectTests
{
    private readonly ClosedFormProjection _projection = new();

    private static readonly CrsOperation _operation = new("EPSG:4326", "text", "name", null, null, false, true, []);

    [Fact]
    public void Equality_leaves_the_operations_out()
    {
        var bare = _projection.Resolve("EPSG:3857");
        var connected = bare with { Operations = [_operation] };

        Assert.True(bare == connected);
        Assert.Equal(bare.GetHashCode(), connected.GetHashCode());
    }

    [Fact]
    public void Every_other_member_counts()
    {
        var crs = _projection.Resolve("EPSG:3857");
        Crs[] others =
        [
            crs with
            {
                Id = "EPSG:5254",
            },
            crs with
            {
                NorthFirst = true,
            },
            crs with
            {
                IsGeographic = true,
            },
            crs with
            {
                MetresPerUnit = 2,
            },
            crs with
            {
                AreaOfUse = new Box(0, 0, 1, 1),
            },
        ];

        Assert.All(others, other => Assert.False(crs == other));
        Assert.False(crs.Equals(null));
    }

    [Theory]
    [InlineData("EPSG:3857")]
    [InlineData("EPSG:4326")]
    [InlineData("CRS:84")]
    public void A_known_table_comes_back_without_operations(string id)
    {
        var table = _projection.Resolve(id) with { Operations = [_operation] };
        ImmutableArray<Crs> others = [_projection.Resolve("EPSG:3857"), _projection.Resolve("CRS:84")];

        var connected = _projection.Connect(table, new Box(0, 0, 1, 1), others);

        Assert.Equal(id, connected.Id);
        Assert.Empty(connected.Operations);
        Assert.Empty(_projection.Connect(table, null, []).Operations);
    }

    [Theory]
    [InlineData("EPSG:5254", null, "EPSG:4326")]
    [InlineData("EPSG:5254", "EPSG:3857", "EPSG:4326")]
    [InlineData("EPSG:3857", "EPSG:5254", "EPSG:5254")]
    public void An_unknown_system_is_an_error_that_names_both(string table, string? other, string to)
    {
        var known = _projection.Resolve("EPSG:3857");
        ImmutableArray<Crs> others = other is null ? [] : [known with { Id = other }];

        var error = Assert.Throws<MapvoltException>(() => _projection.Connect(known with { Id = table }, null, others));

        Assert.Equal(ErrorKind.UnknownCrs, error.Kind);
        Assert.Contains($"'{table}' to '{to}'", error.Message, StringComparison.Ordinal);
    }
}
