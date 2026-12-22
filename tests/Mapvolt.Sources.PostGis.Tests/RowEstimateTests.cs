using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Runs alone, because it counts what the whole process allocates.</summary>
[CollectionDefinition(nameof(AloneInTheProcess), DisableParallelization = true)]
public sealed class AloneInTheProcess;

/// <summary>
/// How many rows the planner expects. The number comes from the first line of a plan, and whoever made the table or view
/// decides about the rest of the plan: its names, its depth and its size.
/// </summary>
[Collection(nameof(AloneInTheProcess))]
public sealed class RowEstimateTests
{
    private const string Schema = ReaderDatabase.Schema;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The numbers stand at the end of the line. PostgreSQL gives 9223372036854775808 for a large join, one more than
    /// a long can hold. -1 means that nobody knows, and it is never an exception.
    /// </summary>
    [Theory]
    [InlineData("Limit  (cost=0.00..38.17 rows=617 width=4)", 617)]
    [InlineData("Limit  (cost=0.00..0.00 rows=0 width=4)", 0)]
    [InlineData("Limit  (cost=0.00..1.00 rows=9223372036854775808 width=4)", long.MaxValue)]
    [InlineData("Custom Scan (X)  (cost=0.00..0.00 rows=100000 width=4)", 100_000)]
    [InlineData("Seq Scan on \"a (cost=0.00..1.00 rows=7 width=4)\"  (cost=0.00..2.00 rows=100 width=4)", 100)]
    [InlineData("Limit  (cost=0.00..inf rows=5 width=4)", -1)]
    [InlineData("Limit  (cost=0.00..NaN rows=5 width=4)", -1)]
    [InlineData("Limit  (cost=0.00..1.00 rows=-5 width=4)", -1)]
    [InlineData("Limit  (cost=0.00..1.00 rows=٣ width=4)", -1)]
    [InlineData("Limit  (cost=0.00..1.00 rows=5 width=4) (actual rows=5)", -1)]
    [InlineData("Limit  (cost=0.00..1.00 rows=5 width=4)\n", -1)]
    [InlineData("[{\"Plan\": {\"Plan Rows\": 5}}]", -1)]
    [InlineData("Limit", -1)]
    [InlineData("", -1)]
    [InlineData(null, -1)]
    public void The_number_of_a_line_is_read_or_unknown(string? line, long rows) =>
        Assert.Equal(rows, Catalog.RowsOf(line));

    [Fact]
    public void A_number_of_101_digits_is_the_largest_one() =>
        Assert.Equal(long.MaxValue, Catalog.RowsOf($"Limit  (cost=0.00..1.00 rows=1{new string('0', 100)} width=4)"));

    /// <summary>The name of a table stands in its plan. One with a line end would split the line of the numbers.</summary>
    [Theory]
    [InlineData("rows_plain")]
    [InlineData("a rows=9")]
    [InlineData("a\"b")]
    [InlineData("x  (cost=0.00..1.00 rows=7 width=4)\nand more")]
    public async Task The_name_of_a_table_does_not_change_its_estimate(string name)
    {
        TestDatabase.ConnectionString();
        var quoted = $"{Schema}.{SqlName.Quote(name)}";
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {quoted};
            CREATE TABLE {quoted} (id int, geom geometry(Point, 3857)) WITH (autovacuum_enabled = false);
            INSERT INTO {quoted} (id) SELECT generate_series(1, 100);
            ANALYZE {quoted};
            """
        );
        await using var connection = await RawConnection.OpenAsync(null);
        var catalog = new Catalog(connection, Ct);

        Assert.Equal(100, await catalog.EstimateRowsAsync(await catalog.FindTableAsync(Layers.Layer(quoted))));
    }

    /// <summary>Each join waits for the one before it, so the plan is 40 levels deep.</summary>
    [Fact]
    public async Task A_view_with_40_nested_joins_has_facts()
    {
        var joins = Enumerable
            .Range(1, 40)
            .Select(i =>
                $"CROSS JOIN LATERAL (SELECT * FROM {Schema}.estimate_few WHERE id = t{i - 1}.id OFFSET 0) t{i}"
            );

        var (facts, _) = await InspectAsync(
            $"SELECT t40.id, t40.geom FROM {Schema}.estimate_few t0 {string.Join(' ', joins)}"
        );

        Assert.Equal(new Box(1, 2, 1, 2), facts.Extent);
    }

    /// <summary>The plan holds the constant. PostgreSQL has to write it, but this process must not keep it.</summary>
    [Fact]
    public async Task A_view_with_a_large_constant_takes_little_memory()
    {
        const int Length = 6_000_000; // as a string more than the limit below

        var (facts, bytes) = await InspectAsync(
            $"SELECT id, geom FROM {Schema}.estimate_few WHERE name <> repeat('x', {Length})"
        );

        Assert.Equal(new Box(1, 2, 1, 2), facts.Extent);
        Assert.True(bytes < 10_000_000, $"The inspection allocated {bytes} bytes.");
    }

    /// <summary>
    /// The facts of a view over a table with one row, and what the inspection allocated. An extent is only read if the
    /// number of rows is known. The first inspection is of the table: it pays for what is loaded once.
    /// </summary>
    private static async Task<(LayerFacts Facts, long Bytes)> InspectAsync(string view)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Schema}.estimate_few CASCADE;
            CREATE TABLE {Schema}.estimate_few (id int PRIMARY KEY, name text, geom geometry(Point, 3857));
            INSERT INTO {Schema}.estimate_few VALUES (1, 'a', 'SRID=3857;POINT(1 2)');
            CREATE VIEW {Schema}.estimate_view AS {view};
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        await source.InspectAsync(Layers.Layer($"{Schema}.estimate_few"), Ct);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var facts = await source.InspectAsync(Layers.Layer($"{Schema}.estimate_view", key: ["id"]), Ct);
        return (facts, GC.GetTotalAllocatedBytes(precise: true) - before);
    }
}
