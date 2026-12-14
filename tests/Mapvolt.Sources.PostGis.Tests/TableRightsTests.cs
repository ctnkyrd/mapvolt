using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The database answers, but does not let the server read one table. That is an error between the document and the
/// table, like a missing column. It must not look like a database that is down.
/// </summary>
public sealed class TableRightsTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Grant = $"GRANT SELECT ON berths TO {RightsSchema.Reader};";
    private static readonly Box _extent = new(0, 0, 20, 20);

    /// <summary>
    /// The kinds of table, because the first statement that reads rows is another one in each of them. With the
    /// extent in the document the inspection of some kinds reads no row at all.
    /// </summary>
    private static readonly Dictionary<string, (string Sql, Box? Extent)> _kinds = new()
    {
        ["table with statistics"] = (RightsSchema.Berths, null),
        ["table with statistics, extent in the document"] = (RightsSchema.Berths, _extent),
        ["table without statistics"] = (RightsSchema.BerthsNeverAnalysed, null),
        ["table without statistics, extent in the document"] = (RightsSchema.BerthsNeverAnalysed, _extent),
        ["empty table"] = ($"CREATE TABLE berths ({RightsSchema.Columns}); ANALYZE berths;", null),
        ["table whose type has no SRID"] = (
            $"CREATE TABLE berths (berth_no int PRIMARY KEY, geom geometry); INSERT INTO berths SELECT q.i, q.g FROM ({RightsSchema.Rows}) q(i, a, b, c, g); ANALYZE berths;",
            null
        ),
        ["view"] = (
            $"{RightsSchema.Berths} ALTER TABLE berths RENAME TO base; CREATE VIEW berths AS SELECT * FROM base;",
            null
        ),
        ["view, extent in the document"] = (
            $"{RightsSchema.Berths} ALTER TABLE berths RENAME TO base; CREATE VIEW berths AS SELECT * FROM base;",
            _extent
        ),
        ["view whose type has no SRID"] = (
            $"{RightsSchema.Berths} ALTER TABLE berths RENAME TO base; CREATE VIEW berths AS SELECT berth_no, ST_Translate(geom, 0, 0) AS geom FROM base;",
            null
        ),
        ["materialised view with a unique index"] = (
            $"{RightsSchema.Berths} ALTER TABLE berths RENAME TO base; CREATE MATERIALIZED VIEW berths AS SELECT * FROM base; CREATE UNIQUE INDEX ON berths (berth_no); ANALYZE berths;",
            null
        ),
        ["materialised view without an index, extent in the document"] = (
            $"{RightsSchema.Berths} ALTER TABLE berths RENAME TO base; CREATE MATERIALIZED VIEW berths AS SELECT * FROM base; ANALYZE berths;",
            _extent
        ),
        ["partitioned table"] = (Partitioned, null),
        ["partitioned table, extent in the document"] = (Partitioned, _extent),
        ["partitioned table, index on the parent"] = (
            $"{Partitioned} CREATE INDEX ON berths USING gist (geom); ANALYZE berths;",
            null
        ),
        ["foreign table"] = (
            """
            CREATE FOREIGN TABLE berths (label text, geom geometry(Point, 3857)) SERVER reader_tests_files
              OPTIONS (program 'printf "a;SRID=3857%sPOINT(1 1)\n" "\;"', format 'text', delimiter ';');
            """,
            null
        ),
    };

    private const string Partitioned = $"""
        CREATE TABLE berths ({RightsSchema.Columns}) PARTITION BY RANGE (berth_no);
        CREATE TABLE berths_low PARTITION OF berths FOR VALUES FROM (0) TO (6);
        CREATE TABLE berths_high PARTITION OF berths FOR VALUES FROM (6) TO (100);
        INSERT INTO berths {RightsSchema.Rows};
        CREATE INDEX ON berths_low USING gist (geom);
        CREATE INDEX ON berths_high USING gist (geom);
        ANALYZE berths;
        """;

    public static readonly TheoryData<string> Kinds = [.. _kinds.Keys];

    public ValueTask InitializeAsync() => RightsSchema.CreateAsync();

    public ValueTask DisposeAsync() => RightsSchema.DropAsync();

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_table_that_may_not_be_read_does_not_fit_the_layer(string kind)
    {
        var (sql, extent) = _kinds[kind];
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(sql);
        await using var sources = RightsSchema.Sources();

        var error = await RightsSchema.RefuseAsync(sources.Get("city"), RightsSchema.Layer(extent: extent));

        RightsSchema.AssertDoesNotFit(output, error, "berths", "SELECT");
    }

    /// <summary>The right on the table itself is enough: none is needed on partitions or on tables behind a view.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task With_the_right_on_the_table_the_layer_is_accepted_and_drawn(string kind)
    {
        var (sql, extent) = _kinds[kind];
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(sql + Grant);
        await using var sources = RightsSchema.Sources();
        var source = sources.Get("city");
        var layer = RightsSchema.Layer(extent: extent);

        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);
        var answer = await RightsSchema.DrawAsync(source, layer, facts);

        var rows = kind switch
        {
            "empty table" => 0,
            "foreign table" => 1,
            _ => 10,
        };
        Assert.Equal(rows, answer.Rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_name_with_capitals_spaces_and_Turkish_letters_is_named_in_the_text(bool withExtent)
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(RightsSchema.Berths + """ALTER TABLE berths RENAME TO "İskele Şube";""");
        await using var sources = RightsSchema.Sources();

        var error = await RightsSchema.RefuseAsync(
            sources.Get("city"),
            RightsSchema.Layer("İskele Şube", withExtent ? _extent : null)
        );

        RightsSchema.AssertDoesNotFit(output, error, "İskele Şube", "SELECT");
    }

    /// <summary>The view may be read, but it reads its table with the rights of the user who asks.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_table_behind_a_view_that_may_not_be_read_does_not_fit_either(bool withExtent)
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            RightsSchema.Berths
                + "ALTER TABLE berths RENAME TO base; CREATE VIEW berths WITH (security_invoker = true) AS SELECT * FROM base;"
                + Grant
        );
        await using var sources = RightsSchema.Sources();

        var error = await RightsSchema.RefuseAsync(
            sources.Get("city"),
            RightsSchema.Layer(extent: withExtent ? _extent : null)
        );

        RightsSchema.AssertDoesNotFit(output, error, "SELECT");
    }

    [Theory]
    [InlineData("table with statistics", false)]
    [InlineData("table with statistics", true)]
    [InlineData("table with statistics, extent in the document", false)]
    [InlineData("table with statistics, extent in the document", true)]
    [InlineData("table without statistics", false)]
    [InlineData("table without statistics", true)]
    [InlineData("view", false)]
    [InlineData("view", true)]
    public async Task A_schema_that_may_not_be_used_is_named_with_the_right_that_is_missing(
        string kind,
        bool mayReadTable
    )
    {
        var (sql, extent) = _kinds[kind];
        await RightsSchema.RunAsync(sql + (mayReadTable ? Grant : ""));
        await using var sources = RightsSchema.Sources();

        var error = await RightsSchema.RefuseAsync(sources.Get("city"), RightsSchema.Layer(extent: extent));

        RightsSchema.AssertDoesNotFit(output, error, "berths", RightsSchema.Name, "USAGE");
    }

    public static readonly TheoryData<string> KindsWithColumns =
    [
        "table with statistics",
        "table with statistics, extent in the document",
        "table without statistics",
        "view",
        "partitioned table",
    ];

    [Theory]
    [MemberData(nameof(KindsWithColumns))]
    public async Task Rights_on_the_columns_of_the_layer_are_enough(string kind)
    {
        var (sql, extent) = _kinds[kind];
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"{sql} GRANT SELECT (berth_no, label, depth, geom) ON berths TO {RightsSchema.Reader};"
        );
        await using var sources = RightsSchema.Sources();
        var source = sources.Get("city");
        var layer = RightsSchema.LayerWithColumns(extent);

        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);
        var answer = await RightsSchema.DrawAsync(source, layer, facts);

        Assert.Equal(10, answer.Rows);
    }

    /// <summary>With one connection, so a connection that is not given back or has changed is seen.</summary>
    [Fact]
    public async Task Other_layers_of_the_source_are_inspected_and_drawn_after_a_refusal()
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"""
            {RightsSchema.BerthsNeverAnalysed}
            CREATE TABLE quays (LIKE berths INCLUDING ALL);
            INSERT INTO quays SELECT * FROM berths;
            GRANT SELECT ON quays TO {RightsSchema.Reader};
            """
        );
        await using var sources = RightsSchema.Sources(
            new PostGisLimits { MaxConnections = 1, Deadline = TimeSpan.FromSeconds(5) }
        );
        var source = sources.Get("city");
        var quays = RightsSchema.Layer("quays");

        for (var round = 0; round < 3; round++)
        {
            await RightsSchema.RefuseAsync(source, RightsSchema.Layer());
            var facts = await source.InspectAsync(quays, TestContext.Current.CancellationToken);
            Assert.Equal(10, (await RightsSchema.DrawAsync(source, quays, facts)).Rows);
        }
    }
}
