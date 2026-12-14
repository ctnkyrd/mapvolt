using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Projection.Tests;

public sealed class FormulaTests(ITestOutputHelper output)
{
    private readonly ClosedFormProjection _projection = new();
    private readonly TestSlot _slot = new();

    private Crs Mercator => _projection.Resolve("EPSG:3857");
    private Crs Wgs84 => _projection.Resolve("EPSG:4326");

    /// <summary>WMS 1.3.0 (OGC 06-042), 6.7.2 and annex B: the axis order follows the definition; CRS:84 is longitude first.</summary>
    [Theory]
    [InlineData("EPSG:3857", false, false, 1.0)]
    [InlineData("EPSG:4326", true, true, 111319.49079327357)]
    [InlineData("CRS:84", false, true, 111319.49079327357)]
    public void Known_systems_have_their_axis_order_and_unit(string id, bool northFirst, bool geographic, double metres)
    {
        var crs = _projection.Resolve(id);

        Assert.Equal(id, crs.Id);
        Assert.Equal(northFirst, crs.NorthFirst);
        Assert.Equal(geographic, crs.IsGeographic);
        Assert.Equal(metres, crs.MetresPerUnit, 1e-9);
    }

    /// <summary>The area of use has the units of the system itself and is east first, also where the axes are north first.</summary>
    [Fact]
    public void The_area_of_use_is_in_the_units_of_the_system()
    {
        const double half = 20037508.342789244;

        Assert.Equal(new Box(-half, -half, half, half), Mercator.AreaOfUse);
        Assert.Equal(new Box(-180, -90, 180, 90), Wgs84.AreaOfUse);
        Assert.Equal(new Box(-180, -90, 180, 90), _projection.Resolve("CRS:84").AreaOfUse);
    }

    [Theory]
    [InlineData("EPSG:5254")]
    [InlineData("epsg:3857")]
    [InlineData("3857")]
    [InlineData("")]
    public void An_unknown_system_is_an_error_that_names_it(string id)
    {
        var error = Assert.Throws<MapvoltException>(() => _projection.Resolve(id));

        Assert.Equal(ErrorKind.UnknownCrs, error.Kind);
        Assert.Contains($"'{id}'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Both_directions_agree_with_ST_Transform_on_20000_points()
    {
        await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
        var ct = TestContext.Current.CancellationToken;
        await connection.OpenAsync(ct);
        var random = new Random(3857);
        var degrees = new double[40_000];
        for (var i = 0; i < degrees.Length; i += 2)
        {
            degrees[i] = (random.NextDouble() * 360) - 180;
            degrees[i + 1] = (random.NextDouble() * 179.98) - 89.99;
        }

        // The places where a formula goes wrong first.
        double[] special =
        [
            0,
            0,
            29,
            41,
            -180,
            85.06,
            180,
            -85.06,
            12,
            89.999,
            30,
            -89.999,
            1e-9,
            1e-9,
            30,
            90,
            30,
            -90,
        ];
        special.CopyTo(degrees, 0);

        var metres = degrees.ToArray();
        Assert.Equal(-1, _projection.Transform(_slot, Wgs84, Mercator, metres));
        var expectedMetres = await TransformInPostGis(connection, degrees, 4326, 3857, ct);
        var forward = Enumerable.Range(0, metres.Length).Max(i => Math.Abs(metres[i] - expectedMetres[i]));

        var back = expectedMetres.ToArray();
        Assert.Equal(-1, _projection.Transform(_slot, Mercator, Wgs84, back));
        var expectedDegrees = await TransformInPostGis(connection, expectedMetres, 3857, 4326, ct);
        // PROJ may name the antimeridian from the other side.
        var inverse = Enumerable
            .Range(0, back.Length)
            .Max(i => Math.Abs(Math.IEEERemainder(back[i] - expectedDegrees[i], 360)));

        output.WriteLine($"largest difference: forward {forward:E2} m, inverse {inverse:E2} degrees");
        Assert.True(forward < 1e-6, $"forward differs by {forward:E2} m");
        Assert.True(inverse < 1e-12, $"inverse differs by {inverse:E2} degrees");
    }

    [Fact]
    public void A_vertex_beyond_the_pole_fails_and_the_others_are_still_transformed()
    {
        double[] xy = [30, 41, 30, 90.5, 30, double.NaN, 31, 41];

        Assert.Equal(1, _projection.Transform(_slot, Wgs84, Mercator, xy));
        Assert.Equal(double.PositiveInfinity, xy[2]);
        Assert.Equal(double.PositiveInfinity, xy[5]);
        Assert.Equal(3450904.2, xy[6], 0.1);
    }

    /// <summary>PROJ turns 190 degrees into -170. A shape that crosses 180 would be torn over the whole map.</summary>
    [Fact]
    public void Longitudes_beyond_180_are_not_wrapped()
    {
        double[] xy = [190, 0];

        _projection.Transform(_slot, Wgs84, Mercator, xy);

        Assert.Equal(21150703.25, xy[0], 0.01);
    }

    [Fact]
    public void Bounds_of_a_box_that_is_not_square_keep_east_first()
    {
        var metres = _projection.TransformBounds(_slot, Wgs84, Mercator, new Box(26, 36, 45, 42))!.Value;

        // cs2cs and ST_Transform: (26 36) and (45 42)
        Assert.Equal(2894306.76, metres.MinX, 0.01);
        Assert.Equal(4300621.37, metres.MinY, 0.01);
        Assert.Equal(5009377.09, metres.MaxX, 0.01);
        Assert.Equal(5160979.44, metres.MaxY, 0.01);

        var back = _projection.TransformBounds(_slot, Mercator, _projection.Resolve("CRS:84"), metres)!.Value;
        Assert.Equal(26, back.MinX, 1e-10);
        Assert.Equal(36, back.MinY, 1e-10);
        Assert.Equal(45, back.MaxX, 1e-10);
        Assert.Equal(42, back.MaxY, 1e-10);
    }

    [Fact]
    public void Bounds_that_reach_a_pole_are_cut_to_the_area_of_use()
    {
        var world = _projection.TransformBounds(_slot, Wgs84, Mercator, new(-180, -90, 180, 90))!.Value;
        Assert.Equal(-20037508.342789244, world.MinX, 1e-6);
        Assert.Equal(-20037508.342789244, world.MinY, 1e-6);
        Assert.Equal(20037508.342789244, world.MaxX, 1e-6);
        Assert.Equal(20037508.342789244, world.MaxY, 1e-6);
        Assert.Null(_projection.TransformBounds(_slot, Wgs84, Mercator, new(0, 89, 10, 91)));
        Assert.Null(_projection.TransformBounds(_slot, Wgs84, Mercator, new(10, 1, 0, 2)));
        Assert.Null(_projection.TransformBounds(_slot, Wgs84, Mercator, new(double.NaN, 1, 0, 2)));
    }

    [Fact]
    public void A_huge_box_in_metres_stays_within_the_poles()
    {
        var degrees = _projection.TransformBounds(_slot, Mercator, Wgs84, new(-1e9, -1e9, 1e9, 1e9))!.Value;

        Assert.InRange(degrees.MinY, -90, -89.99);
        Assert.InRange(degrees.MaxY, 89.99, 90);
    }

    private static async Task<double[]> TransformInPostGis(
        NpgsqlConnection connection,
        double[] xy,
        int from,
        int to,
        CancellationToken ct
    )
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT array_agg(v ORDER BY i, axis) FROM (
              SELECT i, ST_Transform(ST_SetSRID(ST_MakePoint(($1::float8[])[2 * i - 1], ($1::float8[])[2 * i]), $2), $3) AS p
              FROM generate_series(1, array_length($1::float8[], 1) / 2) i OFFSET 0) q,
              LATERAL (VALUES (0, ST_X(p)), (1, ST_Y(p))) a(axis, v)
            """,
            connection
        );
        command.Parameters.Add(new() { Value = xy });
        command.Parameters.Add(new() { Value = from });
        command.Parameters.Add(new() { Value = to });
        return (double[])(await command.ExecuteScalarAsync(ct))!;
    }
}
