using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The advice for a layer without a key. PostgreSQL gives a primary key to tables only: not to a view, a materialized
/// view or a foreign table. So nobody may be told to create one there.
/// </summary>
public sealed class NoKeyAdviceTests : IAsyncLifetime
{
    public ValueTask InitializeAsync() => Surveys.CreateAsync();

    public ValueTask DisposeAsync() => Surveys.DropAsync();

    [Theory]
    [InlineData("TABLE t (id int, geom geometry(Point, 3857))", true)]
    [InlineData("TABLE t (id int, geom geometry(Point, 3857)) PARTITION BY LIST (id)", true)]
    [InlineData("VIEW t AS SELECT id, geom FROM base", false)]
    [InlineData("MATERIALIZED VIEW t AS SELECT id, geom FROM base", false)]
    // A unique index gives it a key only while the column holds no NULL.
    [InlineData(
        "MATERIALIZED VIEW t AS SELECT NULL::int AS id, 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom; "
            + "CREATE UNIQUE INDEX ON t (id)",
        false
    )]
    [InlineData(
        "FOREIGN TABLE t (id int, geom geometry(Point, 3857)) SERVER reader_tests_files OPTIONS (program 'echo')",
        false
    )]
    public async Task Only_a_table_is_told_to_get_a_primary_key(string created, bool canHaveOne)
    {
        await Surveys.SqlAsync(
            $"CREATE TABLE base (id int PRIMARY KEY, geom geometry(Point, 3857)); CREATE {created};"
        );
        await using var sources = ReaderDatabase.Sources();
        var layer = Layers.Layer($"{Surveys.Schema}.t", extent: Layers.Everything);

        var facts = await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken);

        Assert.Empty(facts.Key);
        var said = Assert.Single(facts.Warnings, w => InspectionWarnings.KindOf(w) == InspectionWarning.NoKey);
        Assert.Contains($"\"{Surveys.Schema}\".\"t\": WFS does not offer this layer. ", said, StringComparison.Ordinal);
        Assert.Contains("Name one with key", said, StringComparison.Ordinal);
        Assert.Equal(canHaveOne, said.Contains("primary key", StringComparison.OrdinalIgnoreCase));
    }
}
