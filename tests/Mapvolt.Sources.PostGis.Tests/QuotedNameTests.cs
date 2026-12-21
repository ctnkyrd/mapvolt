using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A schema, a table, an enum and columns whose names need quotes: a quote, a dot, a space, capital and Turkish letters,
/// and a column named like the alias of the table. Each is inspected, drawn, paged and counted with conditions.
/// </summary>
public sealed class QuotedNameTests : IAsyncLifetime
{
    private const string Schema = "\"quoted_names \"\"S.c h\"\"\"";
    private const string Table = $"{Schema}.\"T.a \"\"b\"\"\"";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Setup = $"""
        DROP SCHEMA IF EXISTS {Schema} CASCADE;
        CREATE SCHEMA {Schema};
        CREATE TYPE {Schema}."E""num" AS ENUM ('on', 'off');
        CREATE TABLE {Table} ("I D" int PRIMARY KEY, "St.ate" {Schema}."E""num", t text, "Ünïcode İ" text,
          "Geo m" public.geometry(Point, 4326));
        CREATE INDEX ON {Table} USING gist ("Geo m");
        INSERT INTO {Table} VALUES
          (1, 'on', 'x', 'İstanbul', 'SRID=4326;POINT(29 41)'),
          (2, 'off', 'y', 'ışık', 'SRID=4326;POINT(30 42)'),
          (3, NULL, NULL, NULL, 'SRID=4326;POINT(30 41)');
        ANALYZE {Table};
        """;

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync(Setup);
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        }
    }

    [Fact]
    public async Task Names_that_need_quotes_are_inspected_drawn_and_paged()
    {
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Layers.Layer(Table, geometry: "Geo m", key: ["I D"], extent: new Box(28, 40, 31, 43));
        var facts = await source.InspectAsync(layer, Ct);

        var map = await Layers.ReadAsync(source, [Layers.Query(layer, facts, new Box(28.5, 40.5, 30.5, 42.5))], ct: Ct);
        var page = await Features.ReadAsync(
            source,
            Features.Page(
                layer,
                facts,
                ["St.ate", "t", "Ünïcode İ"],
                filter: new Or([
                    new Like("St.ate", "o%", true),
                    new Compare("Ünïcode İ", CompareOperator.Equal, "ışık"),
                ])
            )
        );
        var count = await Features.ReadAsync(
            source,
            Features.Count(layer, facts, filter: new AnyOf("St.ate", ["on", "off"]))
        );

        Assert.Empty(facts.Warnings);
        Assert.Equal([1L, 2L, 3L], map.Ids());
        Assert.Equal(
            [
                ["1", "on", "x", "İstanbul"],
                ["2", "off", "y", "ışık"],
            ],
            page.Rows.Select(row => row.Values)
        );
        Assert.Equal("2", count.Rows[0].Values[0]);
    }
}
