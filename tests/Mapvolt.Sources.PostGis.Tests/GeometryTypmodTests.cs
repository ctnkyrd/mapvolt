using System.Globalization;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The type modifier of a geometry column is read in C#, so that the inspection calls no function of PostGIS for it.
/// The layout is that of postgis_typmod_type, postgis_typmod_srid and postgis_typmod_dims in PostGIS 3.
/// </summary>
public sealed class GeometryTypmodTests : IAsyncLifetime
{
    private const string Schema = "pinned_typmod";

    private static readonly string[] _kinds =
    [
        "Geometry",
        "Point",
        "LineString",
        "Polygon",
        "MultiPoint",
        "MultiLineString",
        "MultiPolygon",
        "GeometryCollection",
        "CircularString",
        "CompoundCurve",
        "CurvePolygon",
        "MultiCurve",
        "MultiSurface",
        "PolyhedralSurface",
        "Triangle",
        "Tin",
        "NurbsCurve",
    ];

    private static readonly int[] _srids = [0, 1, 2154, 3857, 4326, 998999, 999999];

    public async ValueTask InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            return;
        }

        var columns = new StringBuilder("free public.geometry");
        foreach (var (kind, dims, srid) in Declared())
        {
            columns.Append(
                CultureInfo.InvariantCulture,
                $", \"{kind}{dims}_{srid}\" public.geometry({kind}{dims}, {srid})"
            );
        }

        await ReaderDatabase.RunAsync(
            $"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema}; CREATE TABLE {Schema}.t ({columns}); "
                + $"CREATE TABLE {Schema}.two (id int4 PRIMARY KEY, geom public.geometry(Point, 4326), "
                + "other public.geometry(NurbsCurve, 4326)); "
                + $"INSERT INTO {Schema}.two VALUES (1, 'SRID=4326;POINT(29 41)', NULL)"
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        }
    }

    private static IEnumerable<(string Kind, string Dims, int Srid)> Declared() =>
        from kind in _kinds
        from dims in new[] { "", "Z", "M", "ZM" }
        from srid in _srids
        select (kind, dims, srid);

    /// <summary>Values worked out by hand from the layout, and the edges of each field.</summary>
    [Theory]
    [InlineData(987400, "LineString", 3857, 2)]
    [InlineData(255999807, "TinZM", 999999, 4)]
    [InlineData(319, "TinZM", 1, 4)]
    [InlineData(1107456, "Geometry", 4326, 2)]
    [InlineData(int.MinValue, "Geometry", 0, null)]
    [InlineData(-1, "Geometry", 0, null)]
    [InlineData(0, "Geometry", 0, 2)]
    [InlineData(3, "GeometryZM", 0, 4)]
    [InlineData(6, "PointZ", 0, 3)]
    [InlineData(int.MaxValue, "Invalid typeZM", -1, 4)]
    [InlineData(0x10000000, "Geometry", -1048576, 2)]
    [InlineData(0x0FFFFF00, "Geometry", 1048575, 2)]
    [InlineData(0xFC, "Invalid type", 0, 2)]
    [InlineData(1107520, "NurbsCurve", 4326, 2)]
    [InlineData(1107521, "NurbsCurveM", 4326, 3)]
    [InlineData(66, "NurbsCurveZ", 0, 3)]
    [InlineData(255999811, "NurbsCurveZM", 999999, 4)]
    public void A_type_modifier_decodes_as_PostGIS_does(int typmod, string type, int srid, int? dims)
    {
        Assert.Equal(type, GeometryTypmod.Type(typmod));
        Assert.Equal(srid, GeometryTypmod.Srid(typmod));
        Assert.Equal(dims, GeometryTypmod.Dims(typmod));
    }

    /// <summary>Kind 16 is NurbsCurve, as in PostGIS 3.7. Kinds 17 to 63 are no kind of PostGIS 3.</summary>
    [Fact]
    public void Every_kind_above_the_known_ones_decodes_without_an_error()
    {
        for (var kind = 16; kind <= 63; kind++)
        {
            foreach (var flags in new[] { 0, 1, 2, 3 })
            {
                var typmod = (4326 << 8) | (kind << 2) | flags;
                var name = kind == 16 ? "NurbsCurve" : "Invalid type";

                Assert.Equal(name + (flags >= 2 ? "Z" : "") + (flags % 2 == 1 ? "M" : ""), GeometryTypmod.Type(typmod));
                Assert.Equal(4326, GeometryTypmod.Srid(typmod));
                Assert.Equal(2 + (flags >= 2 ? 1 : 0) + (flags % 2), GeometryTypmod.Dims(typmod));
            }
        }
    }

    /// <summary>476 declared columns and one without a modifier, against the three functions of PostGIS itself.</summary>
    [Fact]
    public async Task Every_declared_column_decodes_as_PostGIS_does()
    {
        var connection = TestDatabase.ConnectionString();
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT a.attname::pg_catalog.text, a.atttypmod, public.postgis_typmod_type(a.atttypmod),
                   public.postgis_typmod_srid(a.atttypmod), public.postgis_typmod_dims(a.atttypmod)
            FROM pg_catalog.pg_attribute a
            WHERE a.attrelid OPERATOR(pg_catalog.=) '{Schema}.t'::pg_catalog.regclass AND a.attnum OPERATOR(pg_catalog.>) 0
            """,
            database
        );
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var (rows, wrong) = (0, new List<string>());
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            var typmod = reader.GetInt32(1);
            var expected = (
                reader.GetString(2),
                reader.GetInt32(3),
                reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4)
            );
            var actual = (GeometryTypmod.Type(typmod), GeometryTypmod.Srid(typmod), GeometryTypmod.Dims(typmod));
            wrong.AddRange(expected == actual ? [] : [$"{reader.GetString(0)} ({typmod}): {actual}, not {expected}"]);
            rows++;
        }

        Assert.Equal(477, rows);
        Assert.Empty(wrong);
    }

    /// <summary>The column mapping of the inspection: the decoded type, its schema, and Z or M.</summary>
    [Theory]
    [InlineData(987400, "LINESTRING", 3857, false)]
    [InlineData(319, "TIN", 1, true)]
    [InlineData(6, "POINT", 0, true)]
    [InlineData(1107456, "GEOMETRY", 4326, false)]
    [InlineData(-1, "GEOMETRY", 0, true)]
    public void A_geometry_column_takes_the_decoded_type_and_the_schema_of_its_type(
        int typmod,
        string name,
        int srid,
        bool mayHaveZOrM
    )
    {
        var type = Catalog.Geometry(Layers.Layer("osm.roads"), "osm.roads", "geom", typmod, "Post\"GIS");

        Assert.Equal(new GeometryType(name, srid, mayHaveZOrM) { Schema = "Post\"GIS" }, type);
    }

    /// <summary>The SRID is written into the statements as a literal, so one outside 0 to 999999 is refused.</summary>
    [Theory]
    [InlineData(256000004, 1000000)]
    [InlineData(0x10000000, -1048576)]
    [InlineData(0x0FFFFF04, 1048575)]
    public void A_column_with_an_SRID_out_of_range_is_refused(int typmod, int srid)
    {
        var error = Assert.Throws<MapvoltException>(() =>
            Catalog.Geometry(Layers.Layer("osm.roads"), "osm.roads", "geom", typmod, "public")
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal(
            $"Layer layer: column geom of table osm.roads has the SRID {srid}, and SRIDs go from 0 to 999999, so this "
                + $"server cannot read it (type modifier {typmod}). PostGIS 3 does not write such a column. Check it "
                + "with \\d osm.roads in psql, and report it if PostGIS made it.",
            error.Message
        );
    }

    /// <summary>Kinds 17 to 63, which PostGIS 3 does not write.</summary>
    [Theory]
    [InlineData(1107524)]
    [InlineData(1107711)]
    public void A_column_of_an_unknown_kind_is_refused(int typmod)
    {
        var error = Assert.Throws<MapvoltException>(() =>
            Catalog.Geometry(Layers.Layer("osm.roads"), "osm.roads", "geom", typmod, "public")
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal(
            $"Layer layer: column geom of table osm.roads has a geometry kind that this server does not know (type "
                + $"modifier {typmod}). PostGIS 3 does not write such a column. Check it with \\d osm.roads in psql, and "
                + "report it if PostGIS made it.",
            error.Message
        );
    }

    /// <summary>A NurbsCurve column has no reader here and no form in TWKB. The text names the kind, not Z or M.</summary>
    [Theory]
    [InlineData(1107520)]
    [InlineData(1107522)]
    [InlineData(1107521)]
    [InlineData(1107523)]
    [InlineData(64)]
    public void A_NurbsCurve_column_is_refused(int typmod)
    {
        var error = Assert.Throws<MapvoltException>(() =>
            Catalog.Geometry(Layers.Layer("osm.roads"), "osm.roads", "geom", typmod, "public")
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal(
            $"Layer layer: column geom of table osm.roads has the geometry kind NurbsCurve, which this server cannot "
                + $"read (type modifier {typmod}). Leave this layer out, or publish a view that converts the column to "
                + "lines, for example with ST_CurveToLine.",
            error.Message
        );
    }

    private static LayerDefinition Two(string? geometry) =>
        Layers.Layer($"{Schema}.two", geometry: geometry, extent: new Box(28, 40, 31, 43));

    /// <summary>Only the column that the layer uses is refused. Another geometry column is not published.</summary>
    [Fact]
    public async Task A_NurbsCurve_column_that_the_layer_does_not_use_is_neither_refused_nor_named()
    {
        await using var sources = ReaderDatabase.Sources();

        var facts = await sources.Get("city").InspectAsync(Two("geom"), TestContext.Current.CancellationToken);

        Assert.Equal("geom", facts.GeometryColumn);
        Assert.DoesNotContain(facts.Warnings, w => w.Contains("other", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_layer_that_uses_a_NurbsCurve_column_is_refused()
    {
        await using var sources = ReaderDatabase.Sources();

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Two("other"), TestContext.Current.CancellationToken)
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal(
            $"Layer layer: column other of table {Schema}.two has the geometry kind NurbsCurve, which this server cannot "
                + "read (type modifier 1107520). Leave this layer out, or publish a view that converts the column to "
                + "lines, for example with ST_CurveToLine.",
            error.Message
        );
    }

    /// <summary>A NurbsCurve column still counts as a geometry column, so the layer must name one.</summary>
    [Fact]
    public async Task A_layer_without_a_geometry_key_must_name_one_of_the_two()
    {
        await using var sources = ReaderDatabase.Sources();

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Two(null), TestContext.Current.CancellationToken)
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal(
            $"Layer layer: table {Schema}.two has several geometry columns. Name one with geometry: geom or other.",
            error.Message
        );
    }
}
