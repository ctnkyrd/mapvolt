using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The texts for a table that cannot be read or found. The reader names every schema, so a missing right on the schema
/// that holds PostGIS also refuses a read, and a name without a schema is never looked up. No database is needed.
/// </summary>
public sealed class UnreadableTextTests
{
    private static readonly PostgresException _refused = new(
        "permission denied for schema gis",
        "ERROR",
        "ERROR",
        PostgresErrorCodes.InsufficientPrivilege
    );

    private static Database City() =>
        new(
            new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1),
            _ => "Host=db;Username=reader",
            new PostGisLimits()
        );

    private static TableInfo Table(string schema, TableKind kind, string postGis)
    {
        var geom = new ColumnInfo(
            "geom",
            ColumnClass.Geometry,
            AttributeType.Text,
            "geometry",
            false,
            new GeometryType("LINESTRING", 3857, false) { Schema = postGis }
        );
        return new TableInfo(1, schema, "roads", kind, false, 5000, [geom], geom);
    }

    [Theory]
    [InlineData(null, "Source city")]
    [InlineData("roads", "Source city, layer roads")]
    public async Task A_refused_read_names_the_three_rights(string? layer, string where)
    {
        await using var database = City();

        var error = database.Translate(_refused, layer);

        Assert.Equal(
            $"{where}: the database does not let this server read the table. Ask the operator to grant SELECT on it, "
                + "USAGE on its schema and USAGE on the schema that holds PostGIS.",
            error.Message
        );
        Assert.Same(_refused, error.InnerException);
    }

    /// <summary>The third right only when PostGIS is in another schema; in the same schema the text is today's.</summary>
    [Fact]
    public void An_unreadable_table_names_the_schema_of_PostGIS_only_when_it_is_another()
    {
        const string View = ". A view with security_invoker needs the same for the tables that it reads";
        var cases = new (TableKind Kind, string PostGis, string Tail)[]
        {
            (TableKind.Table, "Gis\"3", ", and USAGE on schema \"Gis\"\"3\", which holds PostGIS"),
            (TableKind.View, "Gis\"3", ", and USAGE on schema \"Gis\"\"3\", which holds PostGIS" + View),
            (TableKind.Table, "osm", ""),
            (TableKind.View, "osm", View),
        };

        Assert.All(cases, c =>
        {
            var error = Catalog.RefuseUnreadable(Layers.Layer("osm.roads"), Table("osm", c.Kind, c.PostGis), _refused);
            Assert.Equal(
                "Layer layer: the database does not let this server read osm.roads. Grant the user of the "
                    + $"connection USAGE on schema \"osm\" and SELECT on \"osm\".\"roads\"{c.Tail}.",
                error.Message
            );
            Assert.Same(_refused, error.InnerException);
        });
    }

    [Theory]
    [InlineData("a.b.c")]
    [InlineData("\"osm\"x.roads")]
    [InlineData("osm.roads\0")]
    public async Task A_table_name_that_cannot_be_read_asks_for_schema_dot_table(string table)
    {
        await using var connection = new NpgsqlConnection();
        var catalog = new Catalog(connection, TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<MapvoltException>(() => catalog.FindTableAsync(Layers.Layer(table)));

        Assert.Equal(
            $"Layer layer: the table name {table} cannot be read. Write schema.table, and put a name that contains a "
                + "dot in double quotes.",
            error.Message
        );
    }

    /// <summary>A name without a schema is refused before any query, so no text speaks of a search path.</summary>
    [Fact]
    public async Task A_table_name_without_a_schema_is_refused_before_any_query()
    {
        await using var connection = new NpgsqlConnection(); // never opened: a query would throw another exception
        var catalog = new Catalog(connection, TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<MapvoltException>(() => catalog.FindTableAsync(Layers.Layer("roads")));

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.DoesNotContain("search path", error.Message, StringComparison.Ordinal);
        Assert.Equal(
            "Layer layer: the table name roads has no schema. Write schema.table, for example public.roads.",
            error.Message
        );
    }
}
