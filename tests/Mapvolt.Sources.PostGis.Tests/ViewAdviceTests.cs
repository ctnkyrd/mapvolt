using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Where the server cannot read a column, it advises a view. A view shows the rows and columns that its owner may read,
/// so the advice keeps the rights of the user, names no column of the table, and asks for a right on the view only.
/// </summary>
public sealed class ViewAdviceTests
{
    public const string End =
        "Keep security_invoker: the view then shows only what that user may read in the table. PostgreSQL 14 and older do "
        + "not know it. Leave WITH (...) out there, and name only columns whose every row may be public, because the view "
        + "then also shows rows and columns that are closed to that user.";

    private const string Geography = """
        Layer layer: column where of table reader_tests.places has the type geography, which is not supported. As the owner of the table, run: CREATE INDEX ON "reader_tests"."places" USING gist (("where"::"public".geometry)); CREATE VIEW "reader_tests"."places_map" WITH (security_invoker = true) AS SELECT <key>, <columns>, "where"::"public".geometry AS geom FROM "reader_tests"."places"; GRANT SELECT ON "reader_tests"."places_map" TO <user>; Then use the view as table. <key> is a column that is unique and never NULL, <columns> are the other columns that may be public, <user> is the user of the connection.
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What <c>RefuseSrid</c> says after its reason, for the expression that gives EPSG:3857.</summary>
    public static string ForSrid(string expression, string more = "") =>
        "Create a view WITH (security_invoker = true) that names a key, only the other columns that may be public, and "
        + $"{expression} AS geom. Create an index on the same expression on the table. Grant the user of the connection "
        + $"SELECT on the view, and use the view as table{more}. {End}";

    private static async Task<string> RefusedAsync(LayerDefinition layer)
    {
        await using var sources = ReaderDatabase.Sources();
        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(layer, Ct)
        );
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        return error.Message;
    }

    /// <summary>20,000 places from 20 to 40 degrees east, and a column that nobody should publish by accident.</summary>
    private static async Task CreateAsync(string type, string place)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.places CASCADE;
            CREATE TABLE reader_tests.places (id int PRIMARY KEY, name text, secret text, "where" {type});
            INSERT INTO reader_tests.places SELECT i, 'n' || i, 's', {place} FROM generate_series(1, 20000) i;
            """
        );
    }

    /// <summary>
    /// Runs what the text says, with id as key and name as the only other column. GRANT is left out: here the user of
    /// the connection owns the view.
    /// </summary>
    private static async Task FollowAsync(string index, string view, Box box, int srid)
    {
        var filled = view.Replace("<key>, <columns>", "id, name", StringComparison.Ordinal);
        await ReaderDatabase.RunAsync($"{index}; {filled}; ANALYZE reader_tests.places;");
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Layers.Layer("reader_tests.places_map", key: ["id"]);

        var facts = await source.InspectAsync(layer, Ct);
        var answer = await Layers.ReadAsync(source, [Layers.Query(layer, facts, box, tolerance: 1e-6)], ct: Ct);

        Assert.Equal($"EPSG:{srid}", facts.Crs.Id);
        Assert.Equal(["id", "name"], facts.Columns.Select(c => c.Name));
        Assert.InRange(answer.Rows, 10, 12);
        var where = FormattableString.Invariant($"{box.MinX}, {box.MinY}, {box.MaxX}, {box.MaxY}, {srid}");
        var plan = await ReaderDatabase.ListAsync<string>(
            $"EXPLAIN SELECT * FROM reader_tests.places_map WHERE geom && ST_MakeEnvelope({where})"
        );
        Assert.Contains(plan, line => line.Contains("Index", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_statements_for_a_geography_column_give_a_layer_with_an_index()
    {
        await CreateAsync("geography(Point)", "ST_MakePoint(20 + i * 0.001, 40)::geography");

        var text = await RefusedAsync(Layers.Layer("reader_tests.places"));

        Assert.Equal($"{Geography} {End}", text);
        var run = text[text.IndexOf("CREATE INDEX", StringComparison.Ordinal)..].Split("; ");
        await FollowAsync(run[0], run[1], new Box(29, 39, 29.0105, 41), 4326);
    }

    /// <summary>A table that declares its SRID, and one without any, whose SRID the document chose.</summary>
    [Theory]
    [InlineData(5254, null, "\"public\".ST_Transform(\"where\", 3857)")]
    [InlineData(0, 5254, "\"public\".ST_Transform(\"public\".ST_SetSRID(\"where\", 5254), 3857)")]
    public async Task The_expression_for_another_SRID_gives_a_layer_with_an_index(int srid, int? chosen, string advised)
    {
        await CreateAsync($"geometry(Point, {srid})", $"ST_SetSRID(ST_MakePoint(400000 + i * 10, 4100000), {srid})");

        var text = await RefusedAsync(Layers.Layer("reader_tests.places", srid: chosen));

        Assert.Contains($"{advised} AS geom.", text, StringComparison.Ordinal);
        // The box holds 11 places. Its corners are from ST_Transform.
        var box = (
            await ReaderDatabase.ListAsync<double[]>(
                """
                SELECT ARRAY[ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e)]
                FROM ST_Expand(ST_Transform(ST_MakeEnvelope(499995, 4100000, 500105, 4100001, 5254), 3857), 0, 100) e
                """
            )
        )[0];
        await FollowAsync(
            $"CREATE INDEX ON reader_tests.places USING gist ({advised})",
            $"CREATE VIEW reader_tests.places_map WITH (security_invoker = true) AS SELECT id, name, {advised} AS geom FROM reader_tests.places",
            new Box(box[0], box[1], box[2], box[3]),
            3857
        );
    }

    /// <summary>The words between the reason and the shared end are free here, but not what they have to say.</summary>
    internal static void AssertAdvises(string reason, string call, string text)
    {
        Assert.StartsWith(reason, text, StringComparison.Ordinal);
        Assert.EndsWith($" {End}", text, StringComparison.Ordinal);
        var advice = text[reason.Length..^End.Length];
        string[] parts = ["WITH (security_invoker = true)", "columns that may be public", "index", "on the table"];
        Assert.All([.. parts, call, "SELECT on the view"], part =>
            Assert.Contains(part, advice, StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task Mixed_SRIDs_have_the_same_advice()
    {
        await CreateAsync("geometry", "ST_SetSRID(ST_MakePoint(1, 1), CASE i % 2 WHEN 0 THEN 3857 ELSE 4326 END)");

        AssertAdvises(
            "Layer layer: column where of reader_tests.places mixes the SRIDs 3857, 4326. ",
            "\"public\".ST_Transform(\"where\", ",
            await RefusedAsync(Layers.Layer("reader_tests.places"))
        );
    }
}
