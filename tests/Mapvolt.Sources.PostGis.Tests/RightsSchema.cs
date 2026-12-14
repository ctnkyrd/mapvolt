using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The schema <c>rights_tests</c>, new for each test, and a source whose user has no right that the test did not
/// grant. No role is created: the connection changes to a role that every PostgreSQL has and that owns nothing.
/// Grants stay inside the schema and end with it.
/// </summary>
internal static class RightsSchema
{
    public const string Name = "rights_tests";
    public const string Reader = "pg_signal_backend";
    public const string Columns =
        "berth_no int PRIMARY KEY, label text, depth int, remark text, geom geometry(Point, 3857)";
    public const string Rows =
        "SELECT i, 'b' || i, i, 'r', ST_SetSRID(ST_MakePoint(i, i), 3857) FROM generate_series(1, 10) i";

    /// <summary>The table <c>berths</c> with ten rows and statistics.</summary>
    public const string Berths =
        $"CREATE TABLE berths ({Columns}); INSERT INTO berths {Rows}; CREATE INDEX ON berths USING gist (geom); ANALYZE berths;";

    /// <summary>The same without statistics, and nobody makes them during the test.</summary>
    public const string BerthsNeverAnalysed =
        $"CREATE TABLE berths ({Columns}) WITH (autovacuum_enabled = false); INSERT INTO berths {Rows};";

    public static async ValueTask CreateAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Name} CASCADE; CREATE SCHEMA {Name};");
    }

    public static async ValueTask DropAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Name} CASCADE");
        }
    }

    /// <summary>Runs SQL of the owner of the tables, inside the schema.</summary>
    public static Task RunAsync(string sql) =>
        ReaderDatabase.RunAsync($"SET search_path = {Name}, public; SET client_min_messages = warning; {sql}");

    public static Task AllowSchemaAsync() => RunAsync($"GRANT USAGE ON SCHEMA {Name} TO {Reader}");

    public static PostGisSources Sources(PostGisLimits? limits = null) =>
        ReaderDatabase.Sources(
            limits: limits,
            connection: new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString())
            {
                Options = $"-c role={Reader}",
            }.ConnectionString
        );

    public static LayerDefinition Layer(
        string table = "berths",
        Box? extent = null,
        string[]? key = null,
        RowFilter? filter = null,
        string[]? properties = null
    ) =>
        Layers.Layer($"{Name}.{table}", extent: extent, key: key, filter: filter, properties: properties ?? []) with
        {
            Name = "harbour",
        };

    public static async Task<MapvoltException> RefuseAsync(IVectorSource source, LayerDefinition layer) =>
        await Assert.ThrowsAsync<MapvoltException>(async () =>
            await source.InspectAsync(layer, TestContext.Current.CancellationToken)
        );

    public static Task<Layers.Answer> DrawAsync(IVectorSource source, LayerDefinition layer, LayerFacts facts) =>
        Layers.ReadAsync(
            source,
            [Layers.Query(layer, facts, Layers.Everything)],
            ct: TestContext.Current.CancellationToken
        );

    /// <summary>The columns of the layer: geometry, key, filter and properties. The column remark is not one of them.</summary>
    public static LayerDefinition LayerWithColumns(Box? extent, bool namesKey = true) =>
        Layer(
            extent: extent,
            key: namesKey ? ["berth_no"] : null,
            filter: new Compare("depth", CompareOperator.GreaterOrEqual, 0L),
            properties: ["label"]
        );

    /// <summary>The kind of the other errors that a second attempt does not help, our text, and no secret in it.</summary>
    public static void AssertDoesNotFit(ITestOutputHelper output, MapvoltException error, params string[] parts)
    {
        output.WriteLine($"{error.Kind}: {error.Message}");
        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Contains("harbour", error.Message, StringComparison.Ordinal);
        Assert.All(parts, part => Assert.Contains(part, error.Message, StringComparison.Ordinal));

        var connection = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString());
        string?[] secrets = [Reader, connection.Username, connection.Host, connection.Database];
        Assert.All(secrets, secret => Assert.DoesNotContain(secret!, error.Message, StringComparison.Ordinal));
    }
}
