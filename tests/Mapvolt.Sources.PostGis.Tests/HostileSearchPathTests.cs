using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Every statement of the inspection and of the reads, on a connection whose search path puts a schema of planted
/// objects before pg_catalog. Each planted object raises an error when it runs. The tables are really inspected: curves,
/// partitions, SRID 0, a domain over geometry and an enum column. Every function, operator and type in our SQL names
/// its schema, so the answers equal those of a normal connection. This proves the names, independently of the search
/// path that a source fixes, and needs no role.
/// </summary>
public sealed class HostileSearchPathTests : IAsyncLifetime
{
    private const string Data = "hostile_data";
    private const string Hostile = "hostile_path";
    private const string Path = $"{Hostile}, pg_catalog";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Tables = $"""
        CREATE SCHEMA {Data};
        CREATE TYPE {Data}.state AS ENUM ('open', 'closed');
        CREATE DOMAIN {Data}.place AS public.geometry(Point, 4326);
        CREATE TABLE {Data}.curves (id int4 PRIMARY KEY, state {Data}.state, born date, seen timestamp, at timestamptz,
          name varchar(20), geom public.geometry(Geometry, 3857)) WITH (autovacuum_enabled = false);
        INSERT INTO {Data}.curves VALUES
          (1, 'open', '2026-01-02', '2026-01-02 03:04:05', '2026-01-02 03:04:05+00', 'line', 'SRID=3857;LINESTRING(0 0, 10 10)'),
          (2, 'closed', '2025-12-31', '2025-12-31 23:59:59', '2025-12-31 23:59:59+00', 'arc', 'SRID=3857;CIRCULARSTRING(0 0, 5 5, 10 0)'),
          (3, NULL, NULL, NULL, NULL, 'compound', 'SRID=3857;COMPOUNDCURVE((0 0, 1 1), CIRCULARSTRING(1 1, 2 2, 3 1))'),
          (4, 'open', 'infinity', 'infinity', 'infinity', 'mixed', 'SRID=3857;GEOMETRYCOLLECTION(POINT(1 1), LINESTRING(2 2, 3 3))'),
          (5, 'closed', '2026-06-30', '2026-06-30 12:00:00', '2026-06-30 12:00:00+00', 'area', 'SRID=3857;POLYGON((0 0, 4 0, 4 4, 0 4, 0 0))');
        CREATE INDEX ON {Data}.curves USING gist (geom);
        ANALYZE {Data}.curves;
        CREATE TABLE {Data}.parts (district int4, number text, geom public.geometry(MultiPolygon, 3857),
          PRIMARY KEY (district, number)) PARTITION BY LIST (district);
        CREATE TABLE {Data}.parts_1 PARTITION OF {Data}.parts FOR VALUES IN (1) WITH (autovacuum_enabled = false);
        CREATE TABLE {Data}.parts_2 PARTITION OF {Data}.parts FOR VALUES IN (2) WITH (autovacuum_enabled = false);
        INSERT INTO {Data}.parts SELECT 1 + i % 2, i::text, public.ST_Multi(public.ST_MakeEnvelope(i, 0, i + 1, 1, 3857))
          FROM generate_series(1, 40) i;
        CREATE INDEX ON {Data}.parts_1 USING gist (geom);
        CREATE INDEX ON {Data}.parts_2 USING gist (geom);
        ANALYZE {Data}.parts;
        CREATE TABLE {Data}.free (id int8 PRIMARY KEY, geom public.geometry) WITH (autovacuum_enabled = false);
        INSERT INTO {Data}.free SELECT i, public.ST_MakePoint(i, i, i) FROM generate_series(1, 30) i;
        ANALYZE {Data}.free;
        CREATE TABLE {Data}.domained (id int4 PRIMARY KEY, label text, geom {Data}.place) WITH (autovacuum_enabled = false);
        INSERT INTO {Data}.domained SELECT i, 'p' || i, public.ST_SetSRID(public.ST_MakePoint(29 + i * 0.01, 41), 4326)
          FROM generate_series(1, 50) i;
        CREATE INDEX ON {Data}.domained USING gist (geom);
        ANALYZE {Data}.domained;
        CREATE TABLE {Data}.states (state {Data}.state PRIMARY KEY, geom public.geometry(Point, 3857))
          WITH (autovacuum_enabled = false);
        INSERT INTO {Data}.states VALUES ('open', 'SRID=3857;POINT(1 1)'), ('closed', 'SRID=3857;POINT(2 2)');
        ANALYZE {Data}.states;
        """;

    /// <summary>Name and arguments, the type it returns, and the name in its error. Each one raises at once.</summary>
    private static readonly (string Signature, string Returns, string Label)[] _functions =
    [
        ("array_position(pg_catalog.name[], pg_catalog.name)", "pg_catalog.int4", "array_position"),
        ("int4_step(pg_catalog.int4[], pg_catalog.int4)", "pg_catalog.int4[]", "array_agg"),
        ("int4_end(pg_catalog.int4[])", "pg_catalog.int4[]", "array_agg"),
        ("count_step(pg_catalog.int8)", "pg_catalog.int8", "count"),
        ("count_end(pg_catalog.int8)", "pg_catalog.int8", "count"),
        ("text_step(pg_catalog.text, pg_catalog.text, pg_catalog.text)", "pg_catalog.text", "string_agg"),
        ("text_end(pg_catalog.text)", "pg_catalog.text", "string_agg"),
        ("split_part(pg_catalog.text, pg_catalog.text, pg_catalog.int4)", "pg_catalog.text", "split_part"),
        ("isfinite(pg_catalog.date)", "pg_catalog.bool", "isfinite"),
        ("replace(pg_catalog.text, pg_catalog.text, pg_catalog.text)", "pg_catalog.text", "replace"),
        ($"format(pg_catalog.text, {Data}.state)", "pg_catalog.text", "format"),
        ("has_column_privilege(pg_catalog.oid, pg_catalog.int2, pg_catalog.text)", "pg_catalog.bool", "rights"),
        (
            "st_makeenvelope(numeric, numeric, numeric, numeric, pg_catalog.int4)",
            "public.geometry",
            "envelope(numeric)"
        ),
        ("st_makeenvelope(float8, float8, float8, float8)", "public.geometry", "envelope(4)"),
        ("st_astwkb(public.geometry, pg_catalog.int4)", "pg_catalog.bytea", "st_astwkb(2)"),
        ("st_asbinary(public.geometry)", "pg_catalog.bytea", "st_asbinary"),
        ("st_srid(public.geometry)", "pg_catalog.int4", "st_srid"),
        ("st_xmin(public.box2d)", "pg_catalog.float8", "st_xmin(box2d)"),
        ("geometry_op(public.geometry, public.geometry)", "pg_catalog.bool", "a geometry operator"),
        ("varchar_eq(pg_catalog.varchar, pg_catalog.text)", "pg_catalog.bool", "=(varchar, text)"),
        ("int4_float8_eq(pg_catalog.int4, pg_catalog.float8)", "pg_catalog.bool", "=(int4, float8)"),
        ("int8_eq(pg_catalog.int8, pg_catalog.int8)", "pg_catalog.bool", "=(int8, int8)"),
        ("namespace_eq(pg_catalog.oid, pg_catalog.regnamespace)", "pg_catalog.bool", "=(oid, regnamespace)"),
        ("text_like(pg_catalog.text, pg_catalog.text)", "pg_catalog.bool", "~~"),
        ("text_concat(pg_catalog.text, pg_catalog.text)", "pg_catalog.text", "||"),
        // The real textin takes cstring, which no function in SQL or PL/pgSQL may take. A bare textin(enum_out(x))
        // would still find both of these, because the planted enum_out returns text.
        ("enum_out(pg_catalog.anyenum)", "pg_catalog.text", "enum_out"),
        ("textin(pg_catalog.text)", "pg_catalog.text", "textin"),
    ];

    private static string Functions =>
        string.Concat(
            _functions.Select(f =>
                $"CREATE FUNCTION {Hostile}.{f.Signature} RETURNS {f.Returns} LANGUAGE plpgsql "
                + $"AS $$ BEGIN PERFORM {Hostile}.ran('{f.Label}'); RETURN NULL; END $$;\n"
            )
        );

    private static string Planted => $"""
        CREATE SCHEMA {Hostile};
        CREATE FUNCTION {Hostile}.ran(what pg_catalog.text) RETURNS pg_catalog.bool LANGUAGE plpgsql
          AS $$ BEGIN RAISE EXCEPTION 'planted % ran', what; END $$;
        {Functions}
        CREATE FUNCTION {Hostile}.unnest(pg_catalog.int2vector) RETURNS SETOF pg_catalog.int2 LANGUAGE plpgsql
          AS $$ BEGIN PERFORM {Hostile}.ran('unnest'); END $$;
        CREATE DOMAIN {Hostile}.text AS pg_catalog.text CHECK ({Hostile}.ran('type text'));
        CREATE DOMAIN {Hostile}.int4 AS pg_catalog.int4 CHECK ({Hostile}.ran('type int4'));
        CREATE VIEW {Hostile}.pg_settings AS SELECT * FROM pg_catalog.pg_settings WHERE {Hostile}.ran('pg_settings');
        CREATE VIEW {Hostile}.pg_class AS SELECT * FROM pg_catalog.pg_class WHERE {Hostile}.ran('pg_class');
        CREATE AGGREGATE {Hostile}.array_agg(pg_catalog.int4) (SFUNC = {Hostile}.int4_step, STYPE = pg_catalog.int4[],
          FINALFUNC = {Hostile}.int4_end);
        CREATE AGGREGATE {Hostile}.count(*) (SFUNC = {Hostile}.count_step, STYPE = pg_catalog.int8,
          FINALFUNC = {Hostile}.count_end, INITCOND = '0');
        CREATE AGGREGATE {Hostile}.string_agg(pg_catalog.text, pg_catalog.text) (SFUNC = {Hostile}.text_step,
          STYPE = pg_catalog.text, FINALFUNC = {Hostile}.text_end);
        CREATE OPERATOR {Hostile}.&& (LEFTARG = public.geometry, RIGHTARG = public.geometry, FUNCTION = {Hostile}.geometry_op);
        CREATE OPERATOR {Hostile}.@ (LEFTARG = public.geometry, RIGHTARG = public.geometry, FUNCTION = {Hostile}.geometry_op);
        CREATE OPERATOR {Hostile}.= (LEFTARG = pg_catalog.varchar, RIGHTARG = pg_catalog.text, FUNCTION = {Hostile}.varchar_eq);
        CREATE OPERATOR {Hostile}.= (LEFTARG = pg_catalog.int4, RIGHTARG = pg_catalog.float8, FUNCTION = {Hostile}.int4_float8_eq);
        CREATE OPERATOR {Hostile}.= (LEFTARG = pg_catalog.int8, RIGHTARG = pg_catalog.int8, FUNCTION = {Hostile}.int8_eq);
        CREATE OPERATOR {Hostile}.= (LEFTARG = pg_catalog.oid, RIGHTARG = pg_catalog.regnamespace, FUNCTION = {Hostile}.namespace_eq);
        CREATE OPERATOR {Hostile}.~~ (LEFTARG = pg_catalog.text, RIGHTARG = pg_catalog.text, FUNCTION = {Hostile}.text_like);
        CREATE OPERATOR {Hostile}.|| (LEFTARG = pg_catalog.text, RIGHTARG = pg_catalog.text, FUNCTION = {Hostile}.text_concat);
        """;

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Hostile}, {Data} CASCADE; {Tables} {Planted}");
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Hostile}, {Data} CASCADE");
        }
    }

    /// <summary>The layers, each with conditions that use the operators and functions of its column types.</summary>
    public static TheoryData<string> Names => new("curves", "parts", "free", "domained", "states");

    private static (LayerDefinition Layer, RowFilter Asked, RowFilter Drawn) Case(string name) =>
        name switch
        {
            "curves" => (
                Layers.Layer($"{Data}.curves"),
                new Or([
                    new AllOf([new Compare("name", CompareOperator.NotEqual, "none"), new Like("name", "%a%", true)]),
                    new Compare("name", CompareOperator.Equal, "line"),
                    new Compare("state", CompareOperator.Equal, "open"),
                    new Like("state", "c%", false),
                    new Compare("id", CompareOperator.Equal, 1.5),
                    new Compare("born", CompareOperator.GreaterOrEqual, "2026-01-01"),
                    new AnyOf("name", ["arc", "compound"]),
                ]),
                new Compare("state", CompareOperator.Equal, "open")
            ),
            "parts" => (
                Layers.Layer($"{Data}.parts"),
                new Or([
                    new Compare("number", CompareOperator.Equal, "3"),
                    new Like("number", "1%", false),
                    new Compare("district", CompareOperator.Equal, 2L),
                ]),
                new Compare("district", CompareOperator.Equal, 1L)
            ),
            "free" => (
                Layers.Layer($"{Data}.free", srid: 3857),
                new Or([new Compare("id", CompareOperator.Equal, 3L), new Compare("id", CompareOperator.Greater, 25L)]),
                new Compare("id", CompareOperator.Less, 10L)
            ),
            "states" => (
                // The key is an enum, which a map writes as text through the output function of enums.
                Layers.Layer($"{Data}.states"),
                new Or([new Compare("state", CompareOperator.Equal, "open"), new Like("state", "c%", true)]),
                new Compare("state", CompareOperator.NotEqual, "closed")
            ),
            _ => (
                // The estimate of PostGIS refuses a domain column, with or without schemas; the extent avoids it.
                Layers.Layer($"{Data}.domained", extent: new Box(29, 40, 30, 42)),
                new Or([new Compare("label", CompareOperator.Equal, "p3"), new Like("label", "p1%", true)]),
                new Compare("id", CompareOperator.LessOrEqual, 20L)
            ),
        };

    /// <summary>Without this the tests below would prove nothing: an unqualified name finds the planted object.</summary>
    [Theory]
    [InlineData("SELECT 'x'::text", "type text")]
    [InlineData("SELECT NULL::int4", "type int4")]
    [InlineData("SELECT 1 FROM pg_settings", "pg_settings")]
    [InlineData("SELECT count(*) FROM pg_catalog.pg_am", "count")]
    [InlineData("SELECT unnest(indkey) FROM pg_catalog.pg_index", "unnest")]
    [InlineData("SELECT format('%s', 'open'::hostile_data.state)", "format")]
    [InlineData("SELECT enum_out('open'::hostile_data.state)", "enum_out")]
    [InlineData("SELECT textin(enum_out('open'::hostile_data.state))", "enum_out")]
    [InlineData("SELECT textin('x'::pg_catalog.text)", "textin")]
    [InlineData("SELECT ST_MakeEnvelope(-1e38, -1e38, 1e38, 1e38, 3857)", "envelope(numeric)")]
    [InlineData("SELECT ST_AsTWKB(geom, 1) FROM hostile_data.domained", "st_astwkb(2)")]
    [InlineData("SELECT 1 FROM hostile_data.free WHERE id = 3::pg_catalog.int8", "=(int8, int8)")]
    [InlineData("SELECT 1 FROM hostile_data.curves WHERE name = 'line'::pg_catalog.text", "=(varchar, text)")]
    [InlineData(
        "SELECT 1 FROM pg_catalog.pg_type WHERE typnamespace = 'pg_catalog'::pg_catalog.regnamespace",
        "=(oid, regnamespace)"
    )]
    public async Task A_name_without_schema_finds_the_planted_object(string sql, string planted)
    {
        var answer = await RawConnection.AnswerAsync(Path, async connection => $"{await Raw(connection, sql)}");

        Assert.Equal($"error P0001: planted {planted} ran", answer);
    }

    [Fact]
    public async Task The_check_of_the_connection_settings_answers_the_same()
    {
        async Task<string> Check(Npgsql.NpgsqlConnection connection) =>
            $"lost: {await Raw(connection, Database.SettingsCheck, "10000")}";

        var normal = await RawConnection.AnswerAsync(null, Check);
        var hostile = await RawConnection.AnswerAsync(Path, Check);

        Assert.StartsWith("lost: ", normal, StringComparison.Ordinal);
        Assert.Equal(normal, hostile);
    }

    /// <summary>Each question of the catalog on its own connection, so that an error does not decide the next answer.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public async Task Every_question_of_the_inspection_answers_the_same(string name)
    {
        var (layer, _, _) = Case(name);
        TableInfo table;
        await using (var normal = await RawConnection.OpenAsync(null))
        {
            table = await new Catalog(normal, Ct).FindTableAsync(layer);
        }

        var key = table
            .Columns.Where(c => c.Name is "id" or "district" or "number")
            .Select(c => c.Name)
            .ToImmutableArray();
        var questions = new (string Name, Func<Catalog, Task<string>> Ask)[]
        {
            ("table", async c => Describe(await c.FindTableAsync(layer))),
            ("indexes", async c =>
                string.Join(
                    "; ",
                    (await c.IndexesAsync(table, [])).Select(i =>
                        $"{i.IsUnique} {i.IsSpatial} {string.Join(",", i.Columns)}"
                    )
                )
            ),
            ("unreadable", async c => string.Join(",", await c.UnreadableColumnsAsync(table))),
            ("rows", async c => $"{await c.EstimateRowsAsync(table)}"),
            ("order", async c => $"{await c.HasOrderAsync(table, key)}"),
            ("srids", async c => string.Join(",", await c.SampleSridsAsync(table))),
            ("partitions", async c => $"{await c.AllPartitionsHaveSpatialIndexAsync(table)}"),
            ("estimate", async c => $"{await c.EstimatedExtentAsync(table)}"),
            ("exact", async c => $"{await c.ExactExtentAsync(table)}"),
            ("inspection", async c => Describe(await Inspect(c, layer))),
        };

        var differences = new List<string>();
        foreach (var (question, ask) in questions)
        {
            var normal = await RawConnection.AnswerAsync(null, c => ask(new Catalog(c, Ct)));
            var hostile = await RawConnection.AnswerAsync(Path, c => ask(new Catalog(c, Ct)));
            if (hostile != normal)
            {
                differences.Add($"{question}: {hostile}\n  instead of: {normal}");
            }
        }

        Assert.Empty(differences);
    }

    /// <summary>Maps in TWKB and WKB with and without a rule, pages and numbers, with a box and with conditions.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public async Task Maps_pages_and_counts_give_the_same_rows(string name)
    {
        var (layer, asked, drawn) = Case(name);
        await using var sources = ReaderDatabase.Sources();
        var facts = await sources.Get("city").InspectAsync(layer, Ct);
        TableInfo table;
        await using (var normal = await RawConnection.OpenAsync(null))
        {
            table = await new Catalog(normal, Ct).FindTableAsync(layer);
        }

        var box = new Box(-1, -1, 35, 45);
        var columns = facts.Columns.Select(c => c.Name).Except(facts.Key).ToArray();
        var ruled = Layers.Query(layer, facts, box, conditions: [drawn], style: Layers.Style(Layers.Rule(0)));
        var built = new (string Name, MapQuery Statement, bool Sorted)[]
        {
            ("map", MapQuery.Build(Layers.Query(layer, facts, box), table, GeometryEncoding.Twkb)!, true),
            ("map in WKB", MapQuery.Build(Layers.Query(layer, facts, box), table, GeometryEncoding.Wkb)!, true),
            ("map with a rule", MapQuery.Build(ruled, table, GeometryEncoding.Twkb)!, true),
            ("page", MapQuery.Build(Features.Page(layer, facts, columns), table, GeometryEncoding.Twkb)!, false),
            (
                "page with conditions",
                MapQuery.Build(
                    Features.Page(layer, facts, columns, box: box, filter: asked),
                    table,
                    GeometryEncoding.Twkb
                )!,
                false
            ),
            ("count", MapQuery.Build(Features.Count(layer, facts, box, asked), table, GeometryEncoding.Twkb)!, false),
        };

        var differences = new List<string>();
        foreach (var (what, statement, sorted) in built)
        {
            var normal = await RawConnection.AnswerAsync(null, c => RawConnection.RowsAsync(c, statement, sorted));
            var hostile = await RawConnection.AnswerAsync(Path, c => RawConnection.RowsAsync(c, statement, sorted));
            Assert.DoesNotMatch("^(0 rows|error)", normal); // else equal answers would prove nothing
            if (hostile != normal)
            {
                differences.Add($"{what}: {hostile.Split('\n')[0]}\n  instead of: {normal.Split('\n')[0]}");
            }
        }

        Assert.Empty(differences);
    }

    private static async Task<LayerFacts> Inspect(Catalog catalog, LayerDefinition layer)
    {
        var table = await catalog.FindTableAsync(layer);
        return await new Inspector(new ClosedFormProjection(), new PostGisLimits()).InspectAsync(catalog, layer, table);
    }

    private static async Task<object?> Raw(Npgsql.NpgsqlConnection connection, string sql, string? value = null)
    {
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        if (value is not null)
        {
            command.Parameters.Add(
                new Npgsql.NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text }
            );
        }

        return await command.ExecuteScalarAsync(Ct);
    }

    private static string Describe(TableInfo table) =>
        $"{table.Oid} {table.Schema}.{table.Name} {table.Kind} {table.HasChildren} {table.CountedRows} "
        + string.Join("; ", table.Columns)
        + $" geometry {table.GeometryColumn}";

    private static string Describe(LayerFacts facts) =>
        $"{facts.Crs.Id} {facts.OnlyKind} key {string.Join(",", facts.Key)} {facts.KeyIsUnique} {facts.EstimatedRows} "
        + $"{facts.Extent} {string.Join(",", facts.Columns)} {facts.GeometryColumn} {facts.Multi} "
        + string.Join(" / ", facts.Warnings);
}
