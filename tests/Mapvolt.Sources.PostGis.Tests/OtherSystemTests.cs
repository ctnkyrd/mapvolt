using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Tables in a system that the projection knows, besides EPSG:3857 and EPSG:4326.</summary>
public sealed class OtherSystemTests
{
    private static readonly LayerDefinition _layer = Layers.Layer("reader_tests.zones");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A table with a key, an index and statistics, so that an inspection has nothing to warn about.</summary>
    /// <param name="points">A query that gives id, x and y.</param>
    private static async Task CreateAsync(int srid, string points)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.zones CASCADE;
            CREATE TABLE reader_tests.zones (id int PRIMARY KEY, geom geometry(Point, {srid}))
                WITH (autovacuum_enabled = false);
            INSERT INTO reader_tests.zones SELECT id, ST_SetSRID(ST_MakePoint(x, y), {srid}) FROM ({points}) p (id, x, y);
            CREATE INDEX ON reader_tests.zones USING gist (geom);
            ANALYZE reader_tests.zones;
            CREATE VIEW reader_tests.zones_untyped AS SELECT id, ST_Translate(geom, 0, 0) AS geom FROM reader_tests.zones;
            """
        );
    }

    private static PostGisSources Sources(GeometryEncoding transfer = GeometryEncoding.Twkb) =>
        ReaderDatabase.Sources(transfer, projection: new OtherSystems());

    /// <summary>Only the second row lies in the zone. In the view, only the rows say the SRID.</summary>
    [Theory]
    [InlineData("reader_tests.zones", GeometryEncoding.Twkb)]
    [InlineData("reader_tests.zones", GeometryEncoding.Wkb)]
    [InlineData("reader_tests.zones_untyped", GeometryEncoding.Twkb)]
    public async Task A_table_is_accepted_and_read_also_beyond_its_zone(string table, GeometryEncoding transfer)
    {
        await CreateAsync(
            5254,
            "VALUES (1, 100000, 4100000), (2, 500000, 4100000), (3, 950000, 4100000), (4, -9000000, -5000000)"
        );
        await using var sources = Sources(transfer);
        var source = sources.Get("city");
        var layer = Layers.Layer(table, key: ["id"]);

        var facts = await source.InspectAsync(layer, Ct);
        var all = await Layers.ReadAsync(source, [Layers.Query(layer, facts, Layers.Everything)], ct: Ct);
        var east = new Box(900_000, 4_000_000, 1_000_000, 4_200_000);
        var one = await Layers.ReadAsync(source, [Layers.Query(layer, facts, east)], ct: Ct);

        Assert.Equal(OtherSystems.Zone, facts.Crs);
        Assert.Equal([1, 2, 3, 4], all.Ids());
        Assert.Equal([3], one.Ids());
        var place = Assert.Single(one.Shapes).Parts[0][0];
        Assert.Equal(950_000, place[0], 0.005);
        Assert.Equal(4_100_000, place[1], 0.005);
        Assert.DoesNotContain(facts.Warnings, text => text.Contains("SRID", StringComparison.Ordinal));
    }

    /// <summary>
    /// The statistics miss the outermost rows, so 5% are added on each side. In degrees this ends at 180 and 90, and not
    /// at the area of use, which for 4230 is 25 to 45 and 34 to 43. In a zone it does not end.
    /// </summary>
    [Theory]
    [InlineData(5254, 300_000, 3_500_000, 700_000, 4_500_000, 280_000, 3_450_000, 720_000, 4_550_000)]
    [InlineData(4230, 26, 34, 44, 42, 25.1, 33.6, 44.9, 42.4)]
    [InlineData(4230, 24, 32, 46, 44, 22.9, 31.4, 47.1, 44.6)]
    [InlineData(4230, -179, -89, 179, 89, -180, -90, 180, 90)]
    [InlineData(4326, -179, -89, 179, 89, -180, -90, 180, 90)]
    [InlineData(4326, -200, 10, 200, 20, -200, 9.5, 200, 20.5)]
    [InlineData(3857, 0, 0, 1000, 2000, -50, -100, 1050, 2100)]
    public async Task The_estimate_is_widened(
        int srid,
        double x1,
        double y1,
        double x2,
        double y2,
        double west,
        double south,
        double east,
        double north
    )
    {
        await CreateAsync(srid, FormattableString.Invariant($"VALUES (1, {x1}, {y1}), (2, {x2}, {y2})"));
        await using var sources = Sources();

        var facts = await sources.Get("city").InspectAsync(_layer, Ct);

        var near = (x2 - x1) * 1e-4; // the estimate has 32 bits for a number
        var found = facts.Extent!.Value;
        Assert.Equal(west, found.MinX, near);
        Assert.Equal(south, found.MinY, near);
        Assert.Equal(east, found.MaxX, near);
        Assert.Equal(north, found.MaxY, near);
        Assert.Empty(facts.Warnings);
    }

    /// <summary>
    /// Tens are enough for a tolerance of a little more than 5 m, but PostGIS rounds to tens with a 32 bit factor, and
    /// the larger the number, the larger its error. So the farthest corner of the box and the area of use counts. What
    /// is expected comes from ST_AsTWKB with the given digits.
    /// </summary>
    [Theory]
    [InlineData(500_000, 4_100_000, 5.1, -1)]
    [InlineData(40_000_000, 4_100_000, 5.1, 0)]
    [InlineData(-40_000_000, 4_100_000, 5.1, 0)]
    [InlineData(500_000, 40_000_000, 5.1, 0)]
    [InlineData(500_000, -40_000_000, 5.1, 0)]
    [InlineData(1000, 1000, 5.01, 0)] // near the origin, but the area of use is not
    public async Task The_digits_follow_from_the_larger_of_box_and_area_of_use(int x, int y, double most, int digits)
    {
        await CreateAsync(5254, $"SELECT i, {x} + i * 0.7, {y} + i * 0.7 FROM generate_series(1, 200) i");
        await using var sources = Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(_layer, Ct);

        var box = new Box(x, y, x + 150, y + 150);
        var answer = await Layers.ReadAsync(source, [Layers.Query(_layer, facts, box, tolerance: most)], ct: Ct);

        var stored = await ReaderDatabase.ListAsync<double[]>(
            $"""
            SELECT ARRAY[ST_X(p), ST_Y(p)]
            FROM (SELECT id, ST_GeomFromTWKB(ST_AsTWKB(geom, {digits})) AS p FROM reader_tests.zones) s ORDER BY id
            """
        );
        var read = answer.Shapes.OrderBy(shape => shape.Id()).Select(shape => shape.Parts[0][0]).ToArray();
        Assert.Equal(200, read.Length);
        for (var i = 0; i < read.Length; i++)
        {
            var step = (i + 1) * 0.7;
            Assert.InRange(Math.Abs(read[i][0] - (x + step)), 0, most);
            Assert.InRange(Math.Abs(read[i][1] - (y + step)), 0, most);
            Assert.Equal(stored[i][0], read[i][0], 1e-6);
            Assert.Equal(stored[i][1], read[i][1], 1e-6);
        }
    }
}
