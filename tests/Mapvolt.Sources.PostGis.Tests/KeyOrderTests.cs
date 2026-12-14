using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A page is ordered by the key, so WFS needs a key whose type has an order. A map sorts by the text of the key and does
/// not. See also <see cref="FactsTests"/>.
/// </summary>
public sealed class KeyOrderTests : IAsyncLifetime
{
    private const string Place = "reads the place of each row";

    public ValueTask InitializeAsync() => RightsSchema.CreateAsync();

    public ValueTask DisposeAsync() => RightsSchema.DropAsync();

    /// <summary>The user may read the two columns that the layer needs, but not the place of a row.</summary>
    private static async Task<LayerDefinition> CreateAsync(LayerServices services)
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $$"""
            CREATE TABLE documents (doc json, geom geometry(Point, 3857));
            INSERT INTO documents VALUES ('{"a": 1}', 'SRID=3857;POINT(1 2)');
            CREATE INDEX ON documents USING gist (geom);
            ANALYZE documents;
            GRANT SELECT (doc, geom) ON documents TO {{RightsSchema.Reader}};
            """
        );
        return RightsSchema.Layer("documents", key: ["doc"]) with { Services = services };
    }

    [Fact]
    public async Task A_layer_only_for_WMS_keeps_a_key_without_an_order()
    {
        var layer = await CreateAsync(LayerServices.Wms);
        await using var sources = RightsSchema.Sources();
        var source = sources.Get("city");

        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);

        Assert.Equal(["doc"], facts.Key);
        Assert.Equal(["No unique index shows that key (doc) is unique and never NULL."], facts.Warnings);
        Assert.Equal(1, (await RightsSchema.DrawAsync(source, layer, facts)).Rows);
    }

    /// <summary>Without the key a map would read the place of the row, and every map would fail. So the start says it.</summary>
    [Fact]
    public async Task A_layer_that_loses_its_key_is_refused_if_the_place_of_a_row_cannot_be_read()
    {
        var layer = await CreateAsync(LayerServices.Wms | LayerServices.Wfs);
        await using var sources = RightsSchema.Sources();

        var error = await RightsSchema.RefuseAsync(sources.Get("city"), layer);

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Contains(Place, error.Message, StringComparison.Ordinal);
    }
}
