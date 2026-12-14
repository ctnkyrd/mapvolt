using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The user may read some columns of the table, but not all that the layer uses. The inspection has to find that,
/// not the first map.
/// </summary>
public sealed class ColumnRightsTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly Box _extent = new(0, 0, 20, 20);

    public ValueTask InitializeAsync() => RightsSchema.CreateAsync();

    public ValueTask DisposeAsync() => RightsSchema.DropAsync();

    public static readonly TheoryData<string, string, bool> MissingColumns = new()
    {
        { "geom", "berth_no, label, depth, remark", true },
        { "berth_no", "label, depth, remark, geom", true },
        { "berth_no", "label, depth, remark, geom", false }, // the key comes from the primary key of the table
        { "depth", "berth_no, label, remark, geom", true },
        { "label", "berth_no, depth, remark, geom", true },
    };

    [Theory]
    [MemberData(nameof(MissingColumns))]
    public async Task A_column_of_the_layer_that_may_not_be_read_is_named(string column, string granted, bool namesKey)
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"{RightsSchema.Berths} GRANT SELECT ({granted}) ON berths TO {RightsSchema.Reader};"
        );
        await using var sources = RightsSchema.Sources();
        var source = sources.Get("city");

        foreach (var extent in new Box?[] { null, _extent })
        {
            var error = await RightsSchema.RefuseAsync(source, RightsSchema.LayerWithColumns(extent, namesKey));

            RightsSchema.AssertDoesNotFit(output, error, "berths", column, "SELECT");
        }
    }

    /// <summary>
    /// Without a key the map reads the place of each row, and rights on columns do not cover it. Both answers are
    /// right: a refusal at the inspection, or a layer that can be drawn. An accepted layer that fails is not.
    /// </summary>
    [Fact]
    public async Task A_layer_without_a_key_and_with_rights_on_columns_is_refused_or_drawn()
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"""
            CREATE TABLE berths (label text, geom geometry(Point, 3857));
            INSERT INTO berths VALUES ('a', 'SRID=3857;POINT(1 1)');
            ANALYZE berths;
            GRANT SELECT (label, geom) ON berths TO {RightsSchema.Reader};
            """
        );
        await using var sources = RightsSchema.Sources();
        var source = sources.Get("city");
        var layer = RightsSchema.Layer(extent: _extent, properties: ["label"]);

        LayerFacts facts;
        try
        {
            facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);
        }
        catch (MapvoltException error)
        {
            RightsSchema.AssertDoesNotFit(output, error, "berths", "SELECT");
            return;
        }

        Assert.Equal(1, (await RightsSchema.DrawAsync(source, layer, facts)).Rows);
    }
}
