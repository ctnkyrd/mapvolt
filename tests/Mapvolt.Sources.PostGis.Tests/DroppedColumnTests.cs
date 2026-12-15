using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A column goes away after the inspection, and its name still means something to PostgreSQL: the table itself, a name
/// that a statement could give to the table, or a function that takes a whole row. A name that means the row is never
/// equal to a value, so a filter with "not equal" would let every row through.
/// </summary>
public sealed class DroppedColumnTests
{
    private const string Name = "reader_tests.dropped";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>"dropped" is the name of the table.</summary>
    public static readonly TheoryData<string> Columns = ["t", "t1", "to_json", "row_to_json", "dropped"];

    /// <summary>Two rows. The column is an enumeration, which is compared and read as text.</summary>
    internal static async Task<LayerDefinition> CreateAsync(string column, bool isKey, bool isFilter)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Name};
            DROP TYPE IF EXISTS reader_tests.visibility;
            CREATE TYPE reader_tests.visibility AS ENUM ('open', 'hidden');
            CREATE TABLE {Name} (id int PRIMARY KEY, {column} reader_tests.visibility, secret text,
                                  geom geometry(Point, 3857){(column == "t1" ? ", t text" : "")});
            INSERT INTO {Name} VALUES (1, 'open', 'a', 'SRID=3857;POINT(1 1)'), (2, 'hidden', 'b', 'SRID=3857;POINT(2 2)');
            """
        );
        return Layers.Layer(
            Name,
            key: [isKey ? column : "id"],
            filter: isFilter ? new Compare(column, CompareOperator.NotEqual, "hidden") : null
        );
    }

    internal static Task DropAsync(string column) =>
        ReaderDatabase.RunAsync($"ALTER TABLE {Name} DROP COLUMN {column}");

    /// <summary>The key can come from an older inspection than the columns, so both count.</summary>
    [Theory]
    [InlineData("t", "id", "T", "roads")]
    [InlineData("t1", "id", "t")]
    [InlineData("t2", "t1", "t")]
    [InlineData("t4", "t", "t1", "t2", "t3", "t5")]
    public void The_table_has_a_name_that_is_no_column(string alias, string key, params string[] columns)
    {
        var geometry = new ColumnInfo("geom", ColumnClass.Geometry, AttributeType.Bytes, "geometry", false, null);
        var table = new TableInfo(
            1,
            "osm",
            "roads",
            TableKind.Table,
            false,
            1,
            [
                .. columns.Select(c => new ColumnInfo(c, ColumnClass.Text, AttributeType.Text, "text", true, null)),
                geometry,
            ],
            geometry
        );

        Assert.Equal($"FROM \"osm\".\"roads\" AS {alias}", table.From([key]));
    }

    [Theory]
    [MemberData(nameof(Columns))]
    public Task A_map_whose_filter_lost_its_column_is_an_error(string column) =>
        CheckMapAsync(column, isKey: false, rowsBefore: 1);

    [Theory]
    [MemberData(nameof(Columns))]
    public Task A_map_whose_key_went_away_is_an_error(string column) =>
        CheckMapAsync(column, isKey: true, rowsBefore: 2);

    private static async Task CheckMapAsync(string column, bool isKey, int rowsBefore)
    {
        var layer = await CreateAsync(column, isKey, isFilter: !isKey);
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var query = Layers.Query(layer, await source.InspectAsync(layer, Ct), Layers.Everything);
        Assert.Equal(rowsBefore, (await Layers.ReadAsync(source, [query], ct: Ct)).Rows);

        await DropAsync(column);
        Layers.Answer? answer = null;
        var error = await Record.ExceptionAsync(async () => answer = await Layers.ReadAsync(source, [query], ct: Ct));

        Assert.True(answer is null, $"the map came, with {answer?.Rows} rows");
        Assert.Contains("the table has changed", Assert.IsType<MapvoltException>(error).Message);
    }
}
