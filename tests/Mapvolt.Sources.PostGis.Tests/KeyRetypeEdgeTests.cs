using Mapvolt.Core;
using Mapvolt.Testing;
using static Mapvolt.Sources.PostGis.Tests.ReadRefusedTests;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Two edges of the check of a retyped key. The types of a result are known before its first row, so a table without
/// rows is reported as well. A type that the driver has not loaded has no name there, so the log names its number.
/// </summary>
public sealed class KeyRetypeEdgeTests : IAsyncLifetime
{
    private const string Empty = "reader_tests.retype_empty";
    private const string Late = "reader_tests.retype_late";
    private const string LateType = "reader_tests.retype_late_kind";
    private const string Integers = "smallint, integer or bigint";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync(
                $"""
                DROP TABLE IF EXISTS {Empty}, {Late};
                DROP TYPE IF EXISTS {LateType};
                """
            );
        }
    }

    /// <summary>A table with an integer key, and the given rows.</summary>
    private static Task CreateAsync(string table, string rows) =>
        ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {table};
            CREATE TABLE {table} (id int4 PRIMARY KEY, geom geometry(Point, 4326), kind text)
              WITH (autovacuum_enabled = false);
            {rows}
            ANALYZE {table};
            """
        );

    /// <summary>The extent is given, so that the facts do not depend on statistics of a table that was rewritten.</summary>
    private static LayerDefinition Rows(string name, string table) =>
        Layers.Layer(table, extent: new Box(0, 0, 3, 3)) with
        {
            Name = name,
        };

    private static LayerQuery Map(LayerDefinition layer, LayerFacts facts) =>
        Layers.Query(layer, facts, Layers.Everything);

    /// <summary>What a map and Capabilities can tell of a layer, compared as the host compares facts.</summary>
    private static bool SameFacts(LayerFacts a, LayerFacts b) =>
        a.Key.SequenceEqual(b.Key) && a.Columns.SequenceEqual(b.Columns) && Plain(a) == Plain(b);

    private static LayerFacts Plain(LayerFacts facts) =>
        facts with
        {
            Key = default,
            Columns = default,
            Warnings = default,
            EstimatedRows = 0,
            PolygonsOverlap = null,
        };

    /// <summary>The only query of the read ends with a retyped column, no chunk comes, and the cause has this text.</summary>
    private static async Task RetypedAsync(IVectorSource source, LayerQuery query, string cause)
    {
        var layer = query.Layer.Definition.Name;
        var (chunks, error) = await RefusedAsync(source, query);
        Assert.Empty(chunks);
        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(Changed(layer), error.Message);
        Assert.Equal(layer, error.StaleLayer);
        Assert.Equal(cause, Assert.IsType<InvalidCastException>(error.InnerException).Message);
    }

    /// <summary>
    /// No row is read, so no byte could be misread. The layer is still named as stale, so that its facts follow the
    /// table before the first row arrives.
    /// </summary>
    [Fact]
    public async Task An_empty_table_whose_integer_key_became_text_is_stale_and_the_inspection_gives_its_new_type()
    {
        await CreateAsync(Empty, rows: "");
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows("empty", Empty);
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Equal(0, (await Layers.ReadAsync(source, [Map(layer, facts)], ct: Ct)).Rows);

        await ReaderDatabase.RunAsync($"ALTER TABLE {Empty} ALTER COLUMN id TYPE text");

        await RetypedAsync(
            source,
            Map(layer, facts),
            $"Layer empty: the database now sends column id as text, but the statement was built for {Integers}."
        );
        var now = await source.InspectAsync(layer, Ct);
        Assert.Equal(AttributeType.Text, now.Columns.Single(c => c.Name == "id").Type);
        Assert.False(SameFacts(facts, now), "the inspection gave the same facts");
        Assert.Equal(0, (await Layers.ReadAsync(source, [Map(layer, now)], ct: Ct)).Rows);
    }

    /// <summary>
    /// The connection of the source loaded the types of the database before the enumeration existed, so the driver
    /// knows only its number. The log names the type by that number, which the operator can look up in pg_type.
    /// </summary>
    [Fact]
    public async Task A_key_retyped_to_a_type_the_driver_has_not_loaded_is_named_by_its_number()
    {
        await CreateAsync(
            Late,
            rows: $"INSERT INTO {Late} VALUES (1, 'SRID=4326;POINT(1 1)', 'a'), (2, 'SRID=4326;POINT(2 2)', 'b');"
        );
        await ReaderDatabase.RunAsync($"DROP TYPE IF EXISTS {LateType}");
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows("late", Late);
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, (await Layers.ReadAsync(source, [Map(layer, facts)], ct: Ct)).Rows);

        await ReaderDatabase.RunAsync(
            $"""
            CREATE TYPE {LateType} AS ENUM ('1', '2');
            ALTER TABLE {Late} ALTER COLUMN id TYPE {LateType} USING id::text::{LateType};
            """
        );
        var oid = Assert.Single(await ReaderDatabase.ListAsync<uint>($"SELECT '{LateType}'::regtype::oid"));

        await RetypedAsync(
            source,
            Map(layer, facts),
            $"Layer late: the database now sends column id as type {oid}, but the statement was built for {Integers}."
        );
        var now = await source.InspectAsync(layer, Ct);
        Assert.False(SameFacts(facts, now), "the inspection gave the same facts");
        Assert.Equal(2, (await Layers.ReadAsync(source, [Map(layer, now)], ct: Ct)).Rows);
    }
}
