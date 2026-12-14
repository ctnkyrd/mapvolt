using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Rights on single columns, the other cases: whoever does what the error says gets a layer that can be drawn, and a
/// layer whose maps can be drawn is not refused. Every table has ten rows, and nobody but the test grants rights.
/// </summary>
public sealed class ColumnRightsCasesTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Odd = "\"Ölçü \"\"x\"\".y\"";

    private static readonly RowFilter _everyKind = new AllOf([
        new Compare("berth_no", CompareOperator.GreaterOrEqual, 1L),
        new AllOf([new AnyOf("label", ["b1", "b2"]), new AllOf([new IsNull("remark")])]),
    ]);

    public ValueTask InitializeAsync() => RightsSchema.CreateAsync();

    public ValueTask DisposeAsync() => RightsSchema.DropAsync();

    private static Task CreateAsync(string sql, string grants) =>
        RightsSchema.RunAsync(
            $"GRANT USAGE ON SCHEMA {RightsSchema.Name} TO PUBLIC; {RightsSchema.Berths} UPDATE berths SET remark = NULL; {sql}; {grants}"
        );

    private static async Task<int> RowsAsync(LayerDefinition layer, string role = RightsSchema.Reader)
    {
        var connection = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString())
        {
            Options = $"-c role={role}",
        };
        await using var sources = ReaderDatabase.Sources(connection: connection.ConnectionString);
        var source = sources.Get("city");
        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);
        return (await RightsSchema.DrawAsync(source, layer, facts)).Rows;
    }

    // ---- what the error says ----

    public static readonly TheoryData<string, string, string, int> Refused = new()
    {
        // table, how it is made (berths exists), what may be read, rows of the map
        { "berths", "SELECT", "(depth, berth_no)", 2 },
        { "berths", "SELECT", "(berth_no, geom, label)", 2 },
        {
            "parts",
            "CREATE TABLE parts (label text, geom geometry(Point, 3857)) PARTITION BY LIST (label)",
            "(label, geom)",
            10
        },
        { "keyless", "CREATE TABLE keyless (label text, geom geometry(Point, 3857))", "(label, geom)", 10 },
        {
            Odd,
            $"CREATE TABLE {Odd} (\"Anahtar, no\" text PRIMARY KEY, \"GEOM\" geometry(Point, 3857))",
            "(\"GEOM\")",
            10
        },
        {
            Odd,
            $"CREATE TABLE {Odd} (\"ığ\"\"ş\" text PRIMARY KEY, \"GEOM\" geometry(Point, 3857))",
            "(\"ığ\"\"ş\")",
            10
        },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Whoever_grants_what_the_error_says_can_draw_the_layer(
        string table,
        string create,
        string readable,
        int rows
    )
    {
        var isPartitioned = create.Contains("PARTITION", StringComparison.Ordinal);
        await CreateAsync(
            create
                + (isPartitioned ? $"; CREATE TABLE rest PARTITION OF {table} DEFAULT" : "")
                + (table == "berths" ? "" : $"; INSERT INTO {table} SELECT label, geom FROM berths"),
            $"GRANT SELECT {readable} ON {table} TO {RightsSchema.Reader}"
        );
        var layer = RightsSchema.Layer(table, filter: table == "berths" ? _everyKind : null);
        await using var sources = RightsSchema.Sources();

        var error = await RightsSchema.RefuseAsync(sources.Get("city"), layer);

        RightsSchema.AssertDoesNotFit(output, error, "SELECT");
        var advice = error.Message[error.Message.LastIndexOf("SELECT", StringComparison.Ordinal)..].TrimEnd('.');
        await RightsSchema.RunAsync($"GRANT {advice} TO {RightsSchema.Reader}");
        Assert.Equal(rows, await RowsAsync(layer));
    }

    // ---- layers that can be drawn ----

    [Theory]
    [InlineData("berths", "SELECT (berth_no), SELECT (geom) ON berths TO PUBLIC")]
    [InlineData("seen", "SELECT (geom) ON seen TO PUBLIC")] // no key: a view has no place of a row to read
    [InlineData("stored", "SELECT (geom) ON stored TO PUBLIC")] // the same, its places change with every refresh
    public async Task A_right_on_the_columns_of_the_layer_is_enough(string table, string grant)
    {
        await CreateAsync(
            "CREATE VIEW seen AS SELECT * FROM berths; CREATE MATERIALIZED VIEW stored AS SELECT * FROM berths",
            $"GRANT {grant}"
        );

        Assert.Equal(10, await RowsAsync(RightsSchema.Layer(table)));
    }

    /// <summary>In every PostgreSQL the role pg_monitor is a member of pg_read_all_stats. Neither can read tables.</summary>
    [Theory]
    [InlineData("keyless", "SELECT")] // also the place of the row
    [InlineData("berths", "SELECT (berth_no, geom)")]
    public async Task A_right_of_a_group_counts(string table, string right)
    {
        await CreateAsync(
            "CREATE TABLE keyless AS SELECT label, geom FROM berths",
            $"GRANT {right} ON {table} TO pg_read_all_stats"
        );

        Assert.Equal(10, await RowsAsync(RightsSchema.Layer(table), "pg_monitor"));
    }

    [Fact]
    public async Task A_unique_index_that_the_layer_does_not_use_needs_no_right()
    {
        await CreateAsync(
            "CREATE MATERIALIZED VIEW stored AS SELECT * FROM berths; CREATE UNIQUE INDEX ON stored (berth_no)",
            $"GRANT SELECT (label, geom) ON stored TO {RightsSchema.Reader}"
        );

        Assert.Equal(10, await RowsAsync(RightsSchema.Layer("stored", key: ["label"])));
    }
}
