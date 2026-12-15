using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>A table with children: its primary key holds for its own rows only, and a query reads the rows of all.</summary>
public sealed class InheritedKeyTests
{
    private static async Task<LayerFacts> InspectAsync(string[]? key, bool partitioned)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            "DROP TABLE IF EXISTS reader_tests.parent CASCADE;"
                + (
                    partitioned
                        ? """
                        CREATE TABLE reader_tests.parent (id int PRIMARY KEY, geom geometry(Point, 3857)) PARTITION BY RANGE (id);
                        CREATE TABLE reader_tests.child PARTITION OF reader_tests.parent FOR VALUES FROM (1) TO (10);
                        INSERT INTO reader_tests.parent VALUES (1, 'SRID=3857;POINT(1 1)');
                        """
                        : """
                        CREATE TABLE reader_tests.parent (id int PRIMARY KEY, geom geometry(Point, 3857));
                        CREATE TABLE reader_tests.child () INHERITS (reader_tests.parent);
                        INSERT INTO reader_tests.parent VALUES (1, 'SRID=3857;POINT(1 1)');
                        INSERT INTO reader_tests.child VALUES (1, 'SRID=3857;POINT(2 2)');
                        """
                )
        );
        await using var sources = ReaderDatabase.Sources();
        return await sources
            .Get("city")
            .InspectAsync(Layers.Layer("reader_tests.parent", key: key), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_key_of_a_table_with_children_is_not_unique(bool named)
    {
        var facts = await InspectAsync(named ? ["id"] : null, partitioned: false);

        Assert.Equal(["id"], facts.Key);
        Assert.False(facts.KeyIsUnique);
        Assert.Contains(facts.Warnings, w =>
            w.Contains("(id)", StringComparison.Ordinal) && w.Contains("repeat or skip", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_key_of_a_partitioned_table_stays_unique(bool named)
    {
        var facts = await InspectAsync(named ? ["id"] : null, partitioned: true);

        Assert.Equal(["id"], facts.Key);
        Assert.True(facts.KeyIsUnique);
        Assert.DoesNotContain(facts.Warnings, w => w.Contains("repeat or skip", StringComparison.Ordinal));
    }
}
