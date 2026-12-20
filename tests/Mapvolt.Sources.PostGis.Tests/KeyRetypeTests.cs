using Mapvolt.Core;
using Mapvolt.Testing;
using static Mapvolt.Sources.PostGis.Tests.ReadRefusedTests;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The reader takes apart the bytes of an integer key, a ctid and a tableoid by itself. When such a column gets another
/// type under a running server, a map built for the old type reads no row of that layer and names it as stale, so that
/// the host inspects it again. A key that changes between smallint, integer and bigint reads on, and so do pages and
/// counts, which turn every value into text. Each case reads with the facts of an inspection made before the change, on
/// the same source.
/// </summary>
public sealed class KeyRetypeTests : IAsyncLifetime
{
    private const string Table = "reader_tests.retype_rows";
    private const string Place = "reader_tests.retype_place";
    private const string Parts = "reader_tests.retype_parts";
    private const string TableA = "reader_tests.retype_a";
    private const string TableB = "reader_tests.retype_b";
    private const string Integers = "smallint, integer or bigint";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync(
                $"""
                DROP VIEW IF EXISTS {Place}, {Parts};
                DROP TABLE IF EXISTS {Table}, {Place}, {Place}_base, {Parts}, {Parts}_base, {TableA}, {TableB},
                  reader_tests.retype_domain, reader_tests.retype_varchar, reader_tests.retype_text;
                DROP DOMAIN IF EXISTS reader_tests.retype_id;
                """
            );
        }
    }

    /// <summary>Two rows with keys 1 and 2, at (1 1) and (2 2).</summary>
    private static Task CreateAsync(string table = Table, string keyType = "int4") =>
        ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {table};
            CREATE TABLE {table} (id {keyType} PRIMARY KEY, geom geometry(Point, 4326), kind text)
              WITH (autovacuum_enabled = false);
            INSERT INTO {table} VALUES (1, 'SRID=4326;POINT(1 1)', 'a'), (2, 'SRID=4326;POINT(2 2)', 'b');
            ANALYZE {table};
            """
        );

    /// <summary>The extent is given, so that the facts do not depend on statistics of a table that was rewritten.</summary>
    private static LayerDefinition Rows(string name = "retyped", string table = Table) =>
        Layers.Layer(table, extent: new Box(0, 0, 3, 3)) with
        {
            Name = name,
        };

    private static LayerQuery Map(LayerDefinition layer, LayerFacts facts) =>
        Layers.Query(layer, facts, Layers.Everything);

    private static Task ToTextAsync(int length, string table = Table) =>
        ReaderDatabase.RunAsync($"ALTER TABLE {table} ALTER COLUMN id TYPE text USING lpad(id::text, {length}, '0')");

    /// <summary>
    /// The text of a table that has changed, the layer named as stale, and a cast error inside that says which column
    /// the database now sends as which type.
    /// </summary>
    private static void AssertRetyped(MapvoltException error, string layer, string column, string type, string expected)
    {
        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(Changed(layer), error.Message);
        Assert.Equal(layer, error.StaleLayer);
        var cause = Assert.IsType<InvalidCastException>(error.InnerException);
        Assert.Equal(
            $"Layer {layer}: the database now sends column {column} as {type}, but the statement was built for "
                + $"{expected}.",
            cause.Message
        );
    }

    /// <summary>The only query of the read ends with a retyped column, and no chunk comes.</summary>
    private static async Task RetypedAsync(
        IVectorSource source,
        LayerQuery query,
        string column,
        string type,
        string expected
    )
    {
        var (chunks, error) = await RefusedAsync(source, query);
        Assert.Empty(chunks);
        AssertRetyped(error, query.Layer.Definition.Name, column, type, expected);
    }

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

    /// <summary>The sort keys of the rows, each with the x of its point, in the order of the keys.</summary>
    private static (UInt128 Key, double X)[] Keys(Layers.Answer answer) =>
        [.. answer.Shapes.Select(s => (s.Key, s.Parts[0][0][0])).Order()];

    // ---- an integer key that became another type ----

    /// <summary>A text of 2, 4 or 8 bytes has the length of a number, and must not be read as one.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task An_integer_key_that_became_text_is_stale_and_the_inspection_gives_its_new_type(int length)
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows();
        var facts = await source.InspectAsync(layer, Ct);
        var before = await Layers.ReadAsync(source, [Map(layer, facts)], ct: Ct);
        Assert.Equal([1L, 2L], before.Ids());

        await ToTextAsync(length);

        await RetypedAsync(source, Map(layer, facts), "id", "text", Integers);
        var now = await source.InspectAsync(layer, Ct);
        Assert.Equal(AttributeType.Text, now.Columns.Single(c => c.Name == "id").Type);
        Assert.False(SameFacts(facts, now), "the inspection gave the same facts");
        var answer = await Layers.ReadAsync(source, [Map(layer, now)], ct: Ct);
        Assert.Equal((2, 0), (answer.Rows, answer.Skipped));
    }

    /// <summary>numeric has a length of its own, double precision has 8 bytes, uuid has 16.</summary>
    [Theory]
    [InlineData("numeric", "id::numeric", "numeric")]
    [InlineData("float8", "id::float8", "double precision")]
    [InlineData("uuid", "md5(id::text)::uuid", "uuid")]
    public async Task An_integer_key_that_became_another_type_is_stale_and_the_inspection_gives_other_facts(
        string type,
        string conversion,
        string name
    )
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows();
        var facts = await source.InspectAsync(layer, Ct);

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} ALTER COLUMN id TYPE {type} USING {conversion}");

        await RetypedAsync(source, Map(layer, facts), "id", name, Integers);
        var now = await source.InspectAsync(layer, Ct);
        Assert.False(SameFacts(facts, now), "the inspection gave the same facts");
    }

    // ---- what reads on ----

    /// <summary>The reader takes all three widths apart, so a change between them is no change of the order.</summary>
    [Theory]
    [InlineData("int4", "int8")]
    [InlineData("int2", "int4")]
    [InlineData("int8", "int4")]
    public async Task An_integer_key_that_changed_its_width_reads_on_with_the_same_sort_keys(string from, string to)
    {
        await CreateAsync(keyType: from);
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows();
        var facts = await source.InspectAsync(layer, Ct);
        var before = await Layers.ReadAsync(source, [Map(layer, facts)], ct: Ct);

        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} ALTER COLUMN id TYPE {to}");

        var after = await Layers.ReadAsync(source, [Map(layer, facts)], ct: Ct);
        Assert.Equal(2, after.Rows);
        Assert.Equal([1L, 2L], after.Ids());
        Assert.Equal(Keys(before), Keys(after));
    }

    /// <summary>
    /// PostgreSQL sends the base type of a domain, so a key of a domain over an integer passes the check on every
    /// read and is ordered by its value.
    /// </summary>
    [Theory]
    [InlineData("int4")]
    [InlineData("int8")]
    public async Task A_key_of_a_domain_over_an_integer_reads_as_a_plain_integer_key(string baseType)
    {
        await CreateAsync();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.retype_domain;
            DROP DOMAIN IF EXISTS reader_tests.retype_id;
            CREATE DOMAIN reader_tests.retype_id AS {baseType};
            """
        );
        await CreateAsync("reader_tests.retype_domain", "reader_tests.retype_id");
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var plain = Rows();
        var domain = Rows("domain", "reader_tests.retype_domain");

        var expected = await Layers.ReadAsync(source, [Map(plain, await source.InspectAsync(plain, Ct))], ct: Ct);
        var answer = await Layers.ReadAsync(source, [Map(domain, await source.InspectAsync(domain, Ct))], ct: Ct);

        Assert.Equal(2, answer.Rows);
        Assert.Equal(Keys(expected), Keys(answer));
    }

    [Fact]
    public async Task Pages_and_counts_of_a_key_that_became_text_read_on_with_the_new_values()
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows();
        var facts = await source.InspectAsync(layer, Ct);

        await ToTextAsync(4);

        var page = await Features.ReadAsync(source, Features.Page(layer, facts, ["kind"]));
        Assert.Equal(["0001", "0002"], page.Column(0));
        var count = await Features.ReadAsync(source, Features.Count(layer, facts));
        Assert.Equal("2", Assert.Single(Assert.Single(count.Rows).Values));
    }

    /// <summary>A text key is only hashed. Its bytes are never taken apart, so another type of text reads on.</summary>
    [Theory]
    [InlineData("varchar(40)", "code")]
    [InlineData("uuid", "md5(code)::uuid")]
    public async Task A_text_key_that_became_another_type_reads_on(string type, string conversion)
    {
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.retype_text;
            CREATE TABLE reader_tests.retype_text (code text PRIMARY KEY, geom geometry(Point, 4326));
            INSERT INTO reader_tests.retype_text VALUES ('a', 'SRID=4326;POINT(1 1)'), ('b', 'SRID=4326;POINT(2 2)');
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows("coded", "reader_tests.retype_text");
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, (await Layers.ReadAsync(source, [Map(layer, facts)], ct: Ct)).Rows);

        await ReaderDatabase.RunAsync(
            $"ALTER TABLE reader_tests.retype_text ALTER COLUMN code TYPE {type} USING {conversion}"
        );

        var answer = await Layers.ReadAsync(source, [Map(layer, facts)], ct: Ct);
        Assert.Equal(2, answer.Rows);
        Assert.Equal(2, answer.Shapes.Select(s => s.Key).Distinct().Count());
    }

    // ---- a place that is no place any more ----

    /// <summary>A view may have a column of its own that is named ctid.</summary>
    [Fact]
    public async Task A_table_without_a_key_that_became_a_view_with_a_ctid_of_its_own_is_stale()
    {
        await ReaderDatabase.RunAsync(
            $"""
            DROP VIEW IF EXISTS {Place};
            DROP TABLE IF EXISTS {Place}, {Place}_base;
            CREATE TABLE {Place} (geom geometry(Point, 4326), kind text);
            INSERT INTO {Place} VALUES ('SRID=4326;POINT(1 1)', 'a'), ('SRID=4326;POINT(2 2)', 'b');
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows("placed", Place);
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, (await Layers.ReadAsync(source, [Map(layer, facts)], ct: Ct)).Rows);

        await ReaderDatabase.RunAsync(
            $"""
            ALTER TABLE {Place} RENAME TO retype_place_base;
            CREATE VIEW {Place} AS SELECT geom, kind, 1::int4 AS ctid FROM {Place}_base;
            """
        );

        await RetypedAsync(source, Map(layer, facts), "ctid", "integer", "tid");
        var now = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, (await Layers.ReadAsync(source, [Map(layer, now)], ct: Ct)).Rows);
    }

    /// <summary>The place in a partition is read with the partition, and the partition must be an oid.</summary>
    [Fact]
    public async Task A_partitioned_table_that_became_a_view_with_a_tableoid_of_its_own_is_stale()
    {
        await ReaderDatabase.RunAsync(
            $"""
            DROP VIEW IF EXISTS {Parts};
            DROP TABLE IF EXISTS {Parts}, {Parts}_base;
            CREATE TABLE {Parts} (geom geometry(Point, 4326), kind text) PARTITION BY LIST (kind);
            CREATE TABLE {Parts}_a PARTITION OF {Parts} FOR VALUES IN ('a');
            CREATE TABLE {Parts}_b PARTITION OF {Parts} FOR VALUES IN ('b');
            INSERT INTO {Parts} VALUES ('SRID=4326;POINT(1 1)', 'a'), ('SRID=4326;POINT(2 2)', 'b');
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Rows("parted", Parts);
        var facts = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, (await Layers.ReadAsync(source, [Map(layer, facts)], ct: Ct)).Rows);

        await ReaderDatabase.RunAsync(
            $"""
            ALTER TABLE {Parts} RENAME TO retype_parts_base;
            CREATE VIEW {Parts} AS SELECT geom, kind, ctid, 1::int4 AS tableoid FROM {Parts}_base;
            """
        );

        await RetypedAsync(source, Map(layer, facts), "tableoid", "integer", "oid");
        var now = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, (await Layers.ReadAsync(source, [Map(layer, now)], ct: Ct)).Rows);
    }

    // ---- several layers, and what a refused read gives back ----

    private static async Task<(IVectorSource Source, LayerQuery A, LayerQuery B)> TwoTablesAsync(PostGisSources sources)
    {
        await CreateAsync(TableA);
        await CreateAsync(TableB);
        var source = sources.Get("city");
        var a = Rows("a", TableA);
        var b = Rows("b", TableB);
        var queryA = Map(a, await source.InspectAsync(a, Ct));
        var queryB = Map(b, await source.InspectAsync(b, Ct));
        await ToTextAsync(4, TableB);
        return (source, queryA, queryB);
    }

    [Fact]
    public async Task In_a_read_of_several_layers_the_layer_whose_key_changed_is_named()
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, a, b) = await TwoTablesAsync(sources);

        var rows = new List<(int Layer, int Count)>();
        var first = await Assert.ThrowsAsync<MapvoltException>(async () =>
        {
            using var lease = new TestLease();
            await foreach (var chunk in source.ReadAsync([a, b], lease, Ct))
            {
                rows.Add((chunk.Layer, chunk.Count));
                chunk.Dispose();
            }
        });
        Assert.Equal(2, rows.Where(r => r.Layer == 0).Sum(r => r.Count));
        Assert.DoesNotContain(rows, r => r.Layer == 1);
        AssertRetyped(first, "b", "id", "text", Integers);

        var (chunks, second) = await RefusedAsync(source, b, a);
        Assert.Empty(chunks);
        AssertRetyped(second, "b", "id", "text", Integers);
    }

    /// <summary>
    /// Many refused reads in a row, half of them after chunks of a layer that fits were handed out, give every
    /// connection and every block back. A read that fits then gets a connection at once: with a connection lost, it
    /// would wait for the deadline and end busy.
    /// </summary>
    [Fact]
    public async Task Reads_refused_for_a_changed_key_give_back_their_connections_and_blocks()
    {
        var limits = new PostGisLimits { MaxConnections = 2, Deadline = TimeSpan.FromSeconds(3) };
        await using var sources = ReaderDatabase.Sources(limits: limits);
        var (source, a, b) = await TwoTablesAsync(sources);
        var lease = new AuditedLease();
        var errors = new List<MapvoltException>();

        for (var read = 0; read < 3 * limits.MaxConnections; read++)
        {
            LayerQuery[] queries = read % 2 == 0 ? [b] : [a, b];
            var chunks = 0;
            errors.Add(
                await Assert.ThrowsAsync<MapvoltException>(async () =>
                {
                    await foreach (var chunk in source.ReadAsync(queries, lease, Ct))
                    {
                        using (chunk)
                        {
                            source.Decode(chunk, lease).Batch.Dispose();
                            chunks++;
                        }
                    }
                })
            );
            Assert.Equal(read % 2 == 1, chunks > 0);
        }

        var answer = await Layers.ReadAsync(source, [a], ct: Ct);
        Assert.Equal([1L, 2L], answer.Ids());
        lease.Dispose();
        Assert.Equal(0, lease.Blocks);
        Assert.Empty(lease.Mistakes);
        Assert.All(errors, error => AssertRetyped(error, "b", "id", "text", Integers));
    }

    // ---- the key kinds that no other read test covers ----

    /// <summary>A varchar key is read and hashed as its text, as a text key with the same values.</summary>
    [Fact]
    public async Task A_varchar_key_gives_the_sort_keys_of_a_text_key_with_the_same_values()
    {
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.retype_varchar, reader_tests.retype_text;
            CREATE TABLE reader_tests.retype_varchar (code varchar(8) PRIMARY KEY, geom geometry(Point, 4326));
            CREATE TABLE reader_tests.retype_text (code text PRIMARY KEY, geom geometry(Point, 4326));
            INSERT INTO reader_tests.retype_varchar VALUES ('a', 'SRID=4326;POINT(1 1)'), ('b', 'SRID=4326;POINT(2 2)');
            INSERT INTO reader_tests.retype_text SELECT * FROM reader_tests.retype_varchar;
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var varchar = Rows("varchar", "reader_tests.retype_varchar");
        var text = Rows("text", "reader_tests.retype_text");

        var answer = await Layers.ReadAsync(source, [Map(varchar, await source.InspectAsync(varchar, Ct))], ct: Ct);
        var expected = await Layers.ReadAsync(source, [Map(text, await source.InspectAsync(text, Ct))], ct: Ct);

        Assert.Equal(2, answer.Shapes.Select(s => s.Key).Distinct().Count());
        Assert.Equal(Keys(expected), Keys(answer));
    }
}
