namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A survey lists a partitioned table and not its partitions. It counts them, so that whoever compares the draft with
/// the database finds every table.
/// </summary>
public sealed class SurveyPartitionTests : IAsyncLifetime
{
    public ValueTask InitializeAsync() => Surveys.CreateAsync();

    public ValueTask DisposeAsync() => Surveys.DropAsync();

    /// <summary>On every level, of every kind and with or without a geometry. The index of a partition is no table.</summary>
    [Fact]
    public async Task Partitions_are_counted_in_the_schema_where_they_lie()
    {
        await Surveys.SqlAsync(
            $"""
            CREATE TABLE a (id int PRIMARY KEY, geom geometry(Point, 3857)) PARTITION BY LIST (id);
            CREATE INDEX ON a USING gist (geom);
            CREATE TABLE a_1 PARTITION OF a FOR VALUES IN (1);
            CREATE TABLE {Surveys.Second}.a_2 PARTITION OF a FOR VALUES IN (2, 3) PARTITION BY LIST (id);
            CREATE TABLE {Surveys.Second}.a_3 PARTITION OF {Surveys.Second}.a_2 FOR VALUES IN (3);
            CREATE TABLE b (id int) PARTITION BY LIST (id);
            CREATE TABLE b_1 PARTITION OF b FOR VALUES IN (1);
            CREATE FOREIGN TABLE b_2 PARTITION OF b FOR VALUES IN (2) SERVER reader_tests_files OPTIONS (program 'echo');
            CREATE TABLE c (id int, geom geometry(Point, 3857)); CREATE TABLE c_child () INHERITS (c);
            CREATE TABLE d_was_one PARTITION OF b FOR VALUES IN (4); ALTER TABLE b DETACH PARTITION d_was_one;
            """
        );

        var first = await Surveys.RunAsync();
        var second = await Surveys.RunAsync(new SurveyOptions(Surveys.Second));

        Assert.Equal(["a", "c", "c_child"], first.Tables.Select(t => t.Name));
        Assert.Equal((2, 3), (first.WithoutGeometry, first.Partitions)); // b and d_was_one
        Assert.Empty(second.Tables);
        Assert.Equal((0, 2), (second.WithoutGeometry, second.Partitions));
        var all = await ReaderDatabase.ListAsync<long>(
            $"SELECT count(*) FROM pg_class WHERE relnamespace = '{Surveys.Schema}'::regnamespace AND relkind IN ('r', 'p', 'v', 'm', 'f')"
        );
        Assert.Equal(all[0], first.Tables.Length + first.WithoutGeometry + first.Partitions);
    }

    [Fact]
    public async Task A_schema_without_partitions_has_none()
    {
        await Surveys.SqlAsync("CREATE TABLE a (id int) PARTITION BY LIST (id); CREATE VIEW b AS SELECT * FROM a;");

        Assert.Equal(0, (await Surveys.RunAsync()).Partitions);
    }
}
