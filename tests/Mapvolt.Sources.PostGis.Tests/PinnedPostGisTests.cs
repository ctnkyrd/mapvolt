using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;
using NpgsqlTypes;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Every function and operator of PostGIS that the statements call exists with exactly these argument types and this
/// result, and works on a connection of the reader, whose search path holds only pg_catalog. In the test database
/// PostGIS is in public.
/// </summary>
public sealed class PinnedPostGisTests
{
    private const string Line = "'SRID=3857;LINESTRING(0 0,2 1)'::public.geometry";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The functions that the statements may call, with their results, measured on PostGIS 3.7.0.</summary>
    public static readonly TheoryData<string, string> Signatures = new()
    {
        { "st_astwkb(public.geometry, int4, int4, int4, bool, bool)", "bytea" },
        { "st_asbinary(public.geometry)", "bytea" },
        { "st_makeenvelope(float8, float8, float8, float8, int4)", "public.geometry" },
        { "st_force2d(public.geometry)", "public.geometry" },
        { "st_envelope(public.geometry)", "public.geometry" },
        { "st_curvetoline(public.geometry, float8, int4, int4)", "public.geometry" },
        { "st_geometrytype(public.geometry)", "text" },
        { "st_npoints(public.geometry)", "int4" },
        { "st_srid(public.geometry)", "int4" },
        { "st_collectionextract(public.geometry, int4)", "public.geometry" },
        { "st_setsrid(public.geometry, int4)", "public.geometry" },
        { "st_collect(public.geometry[])", "public.geometry" },
        { "st_intersects(public.geometry, public.geometry)", "bool" },
        { "st_extent(public.geometry)", "public.box2d" },
        { "st_estimatedextent(text, text, text)", "public.box2d" },
        { "st_xmin(public.box3d)", "float8" },
        { "st_ymin(public.box3d)", "float8" },
        { "st_xmax(public.box3d)", "float8" },
        { "st_ymax(public.box3d)", "float8" },
    };

    private static Database Reader() =>
        new(
            new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1),
            _ => TestDatabase.ConnectionString(),
            new PostGisLimits()
        );

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql, params string[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(Text(value));
        }

        return await command.ExecuteScalarAsync(Ct);
    }

    private static Task<object?> PathAsync(NpgsqlConnection connection) =>
        ScalarAsync(connection, "SELECT pg_catalog.current_setting('search_path')");

    [Theory]
    [MemberData(nameof(Signatures))]
    public async Task A_function_exists_with_its_exact_signature_under_the_pin(string signature, string result)
    {
        await using var database = Reader();
        await using var lease = await database.OpenAsync(Ct);
        Assert.Equal("pg_catalog,pg_temp", await PathAsync(lease.Connection));

        var found = await ScalarAsync(
            lease.Connection,
            "SELECT p.prorettype OPERATOR(pg_catalog.=) pg_catalog.to_regtype($2) FROM pg_catalog.pg_proc p "
                + "WHERE p.oid OPERATOR(pg_catalog.=) pg_catalog.to_regprocedure($1)::pg_catalog.oid",
            "public." + signature,
            result
        );

        Assert.Equal(true, found);
    }

    [Theory]
    [InlineData("&&")]
    [InlineData("@")]
    public async Task An_operator_exists_for_two_geometries_under_the_pin(string name)
    {
        await using var database = Reader();
        await using var lease = await database.OpenAsync(Ct);
        Assert.Equal("pg_catalog,pg_temp", await PathAsync(lease.Connection));

        var found = await ScalarAsync(
            lease.Connection,
            "SELECT pg_catalog.to_regoperator($1) IS NOT NULL",
            $"public.{name}(public.geometry, public.geometry)"
        );

        Assert.Equal(true, found);
    }

    /// <summary>
    /// One call of each, with every argument of its exact type. The expected values follow from the shape: TWKB of a
    /// line with 0 digits is type 2, no flags, 2 points and the deltas (0 0) and (2 1) as zigzag numbers.
    /// </summary>
    [Theory]
    [InlineData(
        $"pg_catalog.encode(public.ST_AsTWKB({Line}, 0, NULL::pg_catalog.int4, NULL::pg_catalog.int4, NULL::pg_catalog.bool, NULL::pg_catalog.bool), 'hex')",
        "02000200000402"
    )]
    [InlineData($"pg_catalog.length(public.ST_AsBinary({Line}))::pg_catalog.text", "41")]
    [InlineData($"public.ST_GeometryType(public.ST_Force2D({Line}))", "ST_LineString")]
    [InlineData(
        $"public.ST_NPoints(public.ST_CurveToLine({Line}, '0.1'::pg_catalog.float8, 1, 1))::pg_catalog.text",
        "2"
    )]
    [InlineData($"public.ST_SRID(public.ST_SetSRID({Line}, 4326))::pg_catalog.text", "4326")]
    [InlineData(
        $"public.ST_GeometryType(public.ST_CollectionExtract(public.ST_Collect(ARRAY[{Line}]), 2))",
        "ST_MultiLineString"
    )]
    [InlineData($"public.ST_Intersects({Line}, public.ST_Envelope({Line}))::pg_catalog.text", "true")]
    [InlineData(
        $"({Line} OPERATOR(public.&&) public.ST_MakeEnvelope('1'::pg_catalog.float8, '0'::pg_catalog.float8, '3'::pg_catalog.float8, '1'::pg_catalog.float8, 3857))::pg_catalog.text",
        "true"
    )]
    [InlineData(
        $"({Line} OPERATOR(public.@) public.ST_MakeEnvelope('1'::pg_catalog.float8, '0'::pg_catalog.float8, '3'::pg_catalog.float8, '1'::pg_catalog.float8, 3857))::pg_catalog.text",
        "false"
    )]
    [InlineData(
        $"pg_catalog.concat_ws(' ', public.ST_XMin(e::public.box3d), public.ST_YMin(e::public.box3d), public.ST_XMax(e::public.box3d), public.ST_YMax(e::public.box3d)) FROM (SELECT public.ST_Extent({Line}) AS e) s",
        "0 0 2 1"
    )]
    public async Task A_call_with_exact_types_works_under_the_pin(string expression, string expected)
    {
        var sql = "SELECT " + expression;
        Assert.Empty(SqlRules.Check(sql, "public", new Dictionary<int, string>(), new HashSet<string>()));
        await using var database = Reader();
        await using var lease = await database.OpenAsync(Ct);
        Assert.Equal("pg_catalog,pg_temp", await PathAsync(lease.Connection));

        Assert.Equal(expected, await ScalarAsync(lease.Connection, sql));
    }

    /// <summary>
    /// The estimate finds its own type through the search path, so it alone runs with PostGIS in the path, for one
    /// read only transaction. The table of 5,000 lines reaches from (1, 1) to (5010.123, 5005.456).
    /// </summary>
    [Fact]
    public async Task The_estimate_works_in_its_own_transaction_and_the_pin_holds_after_it()
    {
        await using var database = Reader();
        await using var lease = await database.OpenAsync(Ct);
        Assert.Equal("pg_catalog,pg_temp", await PathAsync(lease.Connection));
        const string Estimate =
            "SELECT public.ST_XMin(e::public.box3d), public.ST_YMin(e::public.box3d), public.ST_XMax(e::public.box3d), "
            + "public.ST_YMax(e::public.box3d) FROM (SELECT public.ST_EstimatedExtent($1, $2, $3) AS e) s";
        await using var batch = new NpgsqlBatch(lease.Connection)
        {
            BatchCommands =
            {
                new("BEGIN READ ONLY"),
                new("SET LOCAL search_path = pg_catalog, public, pg_temp"),
                new(Estimate) { Parameters = { Text("reader_tests"), Text("roads"), Text("geom") } },
                new("COMMIT"),
            },
        };
        var box = new double[4];
        await using (var reader = await batch.ExecuteReaderAsync(Ct))
        {
            Assert.True(await reader.ReadAsync(Ct));
            for (var i = 0; i < 4; i++)
            {
                box[i] = reader.GetDouble(i);
            }
        }

        double[] exact = [1, 1, 5010.123, 5005.456];
        Assert.All(Enumerable.Range(0, 4), i =>
            Assert.InRange(box[i], exact[i] - (i < 2 ? 1 : 0), exact[i] + (i < 2 ? 0 : 1))
        );
        Assert.Equal("pg_catalog,pg_temp", await PathAsync(lease.Connection));
    }

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };
}
