using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A PostGIS source reads with the search path pg_catalog, so a table name means nothing without its schema. Section
/// 1.2 of the specification, row <c>table</c>: such a name is refused, and the text says how to write it.
/// </summary>
public sealed class TableNameSchemaTests
{
    /// <summary>
    /// The connection text puts the schema of the table into the search path, so a reader that looked a bare name up
    /// there would find the table. The text is section B of the contract, with the prefix and the period of a refusal.
    /// </summary>
    [Fact]
    public async Task A_table_name_without_a_schema_is_refused_even_where_the_search_path_would_find_it()
    {
        await using var sources = ReaderDatabase.Sources(
            connection: new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString())
            {
                SearchPath = $"{ReaderDatabase.Schema},public",
            }.ConnectionString
        );

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Layers.Layer("roads"), TestContext.Current.CancellationToken)
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal(
            "Layer layer: the table name roads has no schema. Write schema.table, for example public.roads.",
            error.Message
        );
    }
}
