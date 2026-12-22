using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Sources.PostGis.Tables;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Every statement names the schema of each function, operator, type and table, calls PostGIS with exact types, and
/// hides no operator, so that an object another role planted in the search path never runs. It is checked on every
/// stored file and on what the builders make for tables of many kinds. No database is needed.
/// </summary>
public sealed partial class QualifiedSqlTests
{
    private const string Quoted = "PostGIS \"3\"";
    private static readonly Box _box = new(3225000, 5010000, 3230000, 5012500);
    private static readonly Dictionary<int, string> _none = [];

    private static readonly RowFilter _every = new AllOf([
        new Compare("id", CompareOperator.Equal, 1L),
        new Compare("lanes", CompareOperator.NotEqual, 2L),
        new Compare("lanes", CompareOperator.Greater, 2L),
        new Compare("lanes", CompareOperator.GreaterOrEqual, 2L),
        new Compare("lanes", CompareOperator.Less, 5L),
        new Compare("lanes", CompareOperator.LessOrEqual, 5L),
        new Compare("width", CompareOperator.Less, 0.1),
        new Compare("length", CompareOperator.Greater, 0.5),
        new Compare("cost", CompareOperator.Equal, 1.5),
        new Compare("tunnel", CompareOperator.Equal, false),
        new Compare("class", CompareOperator.Equal, "x"),
        new Compare("state", CompareOperator.Equal, "open"),
        new Compare("label", CompareOperator.NotEqual, "x"),
        new Compare("built", CompareOperator.LessOrEqual, "2026-12-31"),
        new Compare("opens", CompareOperator.Greater, "10:30:00"),
        new Compare("counted", CompareOperator.Less, "2026-12-31T10:30:00"),
        new Compare("valid to", CompareOperator.GreaterOrEqual, "2026-12-31T10:30:00Z"),
        new Compare("code", CompareOperator.Equal, "a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11"),
        new AnyOf("lanes", [1L, 2L]),
        new AnyOf("state", ["open", "closed"]),
        new AnyOf("class", []),
        new IsNull("pair"),
        new Like("class", "a%", MatchCase: true),
        new Like("state", "op_n", MatchCase: false),
        new Like("label", "x%", MatchCase: true),
        new Like("code", "a0%", MatchCase: true),
        new Not(new Or([new Compare("class", CompareOperator.Equal, "y"), new Or([]), new AllOf([])])),
        new InBox(_box),
    ]);

    /// <summary>The columns of the fixtures of the stored files, and types outside pg_catalog for every kind.</summary>
    private static TableInfo Table(string schema, string geometry, bool z, int srid, TableKind kind = TableKind.Table)
    {
        ColumnInfo Column(string name, ColumnClass c, AttributeType a, string type, bool inCatalog = true) =>
            new(name, c, a, type, true, null) { InCatalog = inCatalog };
        var type = new GeometryType(geometry, srid, z) { Schema = schema };
        var geom = new ColumnInfo("geom", ColumnClass.Geometry, AttributeType.Bytes, "geometry", false, type)
        {
            InCatalog = false,
        };
        ImmutableArray<ColumnInfo> columns =
        [
            Column("id", ColumnClass.Integer, AttributeType.Int64, "int8"),
            Column("class", ColumnClass.Text, AttributeType.Text, "text"),
            Column("lanes", ColumnClass.Integer, AttributeType.Int32, "int4"),
            Column("width", ColumnClass.Real, AttributeType.Double, "float4"),
            Column("length", ColumnClass.Double, AttributeType.Double, "float8"),
            Column("cost", ColumnClass.Decimal, AttributeType.Decimal, "numeric"),
            Column("tunnel", ColumnClass.Boolean, AttributeType.Boolean, "bool"),
            Column("state", ColumnClass.TextByCast, AttributeType.Text, "road_state", inCatalog: false) with
            {
                IsEnum = true,
            },
            Column("felt", ColumnClass.TextByCast, AttributeType.Text, "road_state", inCatalog: false) with
            {
                IsEnum = true,
                IsDomain = true,
            },
            Column("label", ColumnClass.TextByCast, AttributeType.Text, "citext", inCatalog: false),
            Column("built", ColumnClass.Date, AttributeType.Date, "date"),
            Column("opens", ColumnClass.Time, AttributeType.Time, "time"),
            Column("counted", ColumnClass.Timestamp, AttributeType.LocalDateTime, "timestamp"),
            Column("valid to", ColumnClass.TimestampWithZone, AttributeType.Instant, "timestamptz"),
            Column("rest", ColumnClass.Other, AttributeType.Duration, "interval"),
            Column("photo", ColumnClass.Other, AttributeType.Bytes, "bytea"),
            Column("more", ColumnClass.Other, AttributeType.Json, "jsonb"),
            Column("code", ColumnClass.Uuid, AttributeType.Text, "uuid"),
            Column("a \"b\"", ColumnClass.Other, AttributeType.Text, "_int4"),
            Column("pair", ColumnClass.Other, AttributeType.Text, "road_pair", inCatalog: false),
            Column("span", ColumnClass.Other, AttributeType.Text, "road_span", inCatalog: false),
            geom,
        ];
        return new TableInfo(1, "osm", "roads", kind, kind == TableKind.Partitioned, 5000, columns, geom);
    }

    private static IEnumerable<(string Name, MapQuery Built)> Built(TableInfo table)
    {
        LayerFacts Facts(string[] key) =>
            new(new ClosedFormProjection().Resolve("EPSG:3857"), null, [.. key], true, 5000, null, null, [], []);
        var filtered = Layers.Layer("osm.roads", filter: _every);
        var conditions = new[] { _every, new Compare("class", CompareOperator.Equal, "motorway") };
        var style = Layers.Style(Layers.Rule(0), Layers.Rule(1), Layers.Rule());
        string[][] keys =
        [
            [],
            ["id"],
            ["class"],
            ["built"],
            ["state"],
            ["label"],
            ["felt"],
            ["class", "lanes"],
            ["id", "valid to"],
        ];
        foreach (var key in keys)
        {
            foreach (var transfer in new[] { GeometryEncoding.Twkb, GeometryEncoding.Wkb })
            {
                var query = Layers.Query(filtered, Facts(key), _box, 0.05, conditions, style);
                yield return (
                    $"map {transfer} key [{string.Join(", ", key)}]",
                    MapQuery.Build(query, table, transfer)!
                );
            }

            if (key.Length > 0)
            {
                var columns = table.Columns.SkipLast(1).Select(c => c.Name).Where(c => !key.Contains(c)).ToArray();
                var page = Features.Page(filtered, Facts(key), columns, 1000, 2000, _box, _every);
                yield return (
                    $"page key [{string.Join(", ", key)}]",
                    MapQuery.Build(page, table, GeometryEncoding.Wkb)!
                );
            }
        }

        var plain = Layers.Layer("osm.roads");
        yield return (
            "map without box",
            MapQuery.Build(Layers.Query(plain, Facts(["id"])), table, GeometryEncoding.Twkb)!
        );
        yield return ("count", MapQuery.Build(Features.Count(filtered, Facts(["id"]), _box, _every), table, default)!);
        yield return ("count plain", MapQuery.Build(Features.Count(plain, Facts(["id"])), table, default)!);
    }

    public static readonly TheoryData<string> StoredFiles =
    [
        .. Directory
            .GetFiles(Path.Combine(AppContext.BaseDirectory, "sql"), "*.sql")
            .Select(Path.GetFileNameWithoutExtension)
            .Order()
            .Cast<string>(),
    ];

    /// <summary>The fixtures of the stored files give the enum column state a type outside pg_catalog.</summary>
    [Theory]
    [MemberData(nameof(StoredFiles))]
    public void A_stored_statement_names_every_schema(string name)
    {
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "sql", name + ".sql"));
        var values = sql.Split('\n')
            .Where(line => line.StartsWith("-- $", StringComparison.Ordinal))
            .Select(line => line[4..].Split(' ', 3))
            .ToDictionary(
                part => int.Parse(part[0], CultureInfo.InvariantCulture),
                part => Postgres(part[1].TrimEnd(':'))
            );
        var named = PostGisName().Match(sql).Groups[1].Value;
        var schema = named.StartsWith('"')
            ? named[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : named.ToLowerInvariant();

        Assert.Empty(SqlRules.Check(sql, schema, values, new HashSet<string> { "state" }));
    }

    /// <summary>The PostgreSQL type of a value that NpgsqlDbType names.</summary>
    private static string Postgres(string npgsql) =>
        npgsql switch
        {
            "Integer" => "int4",
            "Bigint" => "int8",
            "Double" => "float8",
            "Real" => "float4",
            "Boolean" => "bool",
            _ => npgsql.ToLowerInvariant(),
        };

    /// <summary>The schema of PostGIS in a stored file: the first one, other than pg_catalog, that qualifies its names.</summary>
    [GeneratedRegex(
        """(?<![\w"])("(?:[^"]|"")+"|(?!pg_catalog\.)[a-z_][a-z0-9_$]*)\.(?:st_\w+\s*\(|geometry\b|box3d\b|&&|@)""",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex PostGisName();

    public static readonly TheoryData<string, string, bool, int> Kinds =
    [
        .. from schema in new[] { "postgis", Quoted }
        from geometry in new[] { "LINESTRING", "GEOMETRY" }
        from z in new[] { false, true }
        from srid in new[] { 3857, 0 }
        select (schema, geometry, z, srid),
    ];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void A_built_statement_names_every_schema(string schema, string geometry, bool z, int srid)
    {
        var found = new List<string>();
        foreach (var kind in new[] { TableKind.Table, TableKind.Partitioned, TableKind.View })
        {
            var table = Table(schema, geometry, z, srid, kind);
            var outside = table.Columns.Where(c => !c.InCatalog).Select(c => c.Name).ToHashSet();
            foreach (var (name, built) in Built(table))
            {
                var types = built.Values.Select((v, i) => (i + 1, Postgres(v.NpgsqlDbType.ToString()))).ToDictionary();
                found.AddRange(SqlRules.Check(built.Sql, schema, types, outside).Select(f => $"{kind} {name}: {f}"));
            }

            string[] catalog =
            [
                CatalogSql.SampleSrids(table),
                CatalogSql.ExactExtent(table),
                CatalogSql.HasNull(table, ["id", "class"]),
                CatalogSql.KeyOrder(table, ["id", "class"]),
                CatalogSql.EstimateRows(table),
            ];
            found.AddRange(
                catalog
                    .SelectMany(sql => SqlRules.Check(sql, schema, _none, outside))
                    .Select(f => $"{kind} catalog: {f}")
            );
        }

        Assert.True(
            found.Count == 0,
            $"{found.Count} findings, the first ones:\n" + string.Join('\n', found.Distinct().Take(40))
        );
    }

    /// <summary>The forms that the rules allow, in statements written by hand.</summary>
    [Theory]
    [InlineData("SELECT pg_catalog.count(*)::pg_catalog.text FROM \"osm\".\"roads\" AS t WHERE true")]
    [InlineData(
        "SELECT COALESCE(a, b), GREATEST(1, 2), LEAST(1, 2), ROW(\"state\", \"id\")::pg_catalog.text, ARRAY[1]::pg_catalog.int4[], CURRENT_USER, "
            + "EXISTS (SELECT FROM \"osm\".\"roads\"), CASE WHEN x IS NOT NULL THEN 1 END, \"t\" AT TIME ZONE 'UTC', "
            + "pg_catalog.count(*) FILTER (WHERE a.x IS NULL) FROM pg_catalog.unnest(i.indkey) WITH ORDINALITY k(attnum, position) "
            + "JOIN (VALUES ('a', $1)) AS w (name, value) ON NOT w.name AND w.value OR true LIMIT 1 OFFSET 2"
    )]
    [InlineData("EXPLAIN SELECT 1 FROM \"osm\".\"roads\" LIMIT 9223372036854775807")]
    [InlineData("WITH RECURSIVE base AS (SELECT 1 AS x) SELECT b.x FROM base b")]
    [InlineData("SELECT 1 WHERE c.relkind OPERATOR(pg_catalog.=) ANY ('{r,p}'::pg_catalog.\"char\"[])")]
    [InlineData("SELECT (a OPERATOR(pg_catalog.+) b) OPERATOR(pg_catalog.=) c AND d OPERATOR(pg_catalog.~~) $1")]
    [InlineData("SELECT '-1e38'::pg_catalog.float8, NULL::pg_catalog.int4")]
    [InlineData(
        "SELECT CASE WHEN \"state\" IS NULL THEN NULL ELSE pg_catalog.format('%s', \"state\") END OPERATOR(pg_catalog.=) $1"
    )]
    [InlineData("SELECT \"class\"::pg_catalog.text, t.\"id\"::pg_catalog.text FROM \"osm\".\"roads\" AS t")]
    [InlineData("SELECT pg_catalog.textin(pg_catalog.enum_out(\"state\")) FROM \"osm\".\"roads\" AS t")]
    [InlineData(
        "SELECT \"postgis\".ST_AsTWKB(\"geom\"::\"postgis\".geometry, $1, NULL::pg_catalog.int4, NULL::pg_catalog.int4, "
            + "NULL::pg_catalog.bool, NULL::pg_catalog.bool) FROM \"osm\".\"roads\" AS t "
            + "WHERE \"geom\"::\"postgis\".geometry OPERATOR(\"postgis\".&&) \"postgis\".ST_MakeEnvelope($4, $5, $6, $7, 0)"
    )]
    [InlineData(
        "SELECT \"postgis\".ST_Intersects(\"geom\"::\"postgis\".geometry, \"postgis\".ST_Envelope(\"postgis\".ST_MakeEnvelope("
            + "'-1e38'::pg_catalog.float8, $2, $3, $4, 3857))), \"postgis\".ST_Collect(ARRAY[\"postgis\".ST_SetSRID(\"geom\"::\"postgis\".geometry, 0)])"
    )]
    [InlineData(
        "BEGIN READ ONLY\nSET LOCAL search_path = pg_catalog, \"postgis\", pg_temp\nSELECT \"postgis\".ST_XMin(e::\"postgis\".box3d) "
            + "FROM (SELECT \"postgis\".ST_EstimatedExtent($1, $2, $3) AS e) s\nCOMMIT"
    )]
    [InlineData(
        "SELECT EXISTS (SELECT FROM pg_catalog.pg_namespace n CROSS JOIN LATERAL pg_catalog.aclexplode(COALESCE(n.nspacl, "
            + "pg_catalog.acldefault('n', n.nspowner))) a WHERE n.nspname OPERATOR(pg_catalog.=) $1 AND a.grantee OPERATOR(pg_catalog.=) 0), "
            + "(SELECT pg_catalog.array_agg(w.name ORDER BY w.name) FROM (SELECT r.rolname::pg_catalog.text AS name "
            + "FROM pg_catalog.pg_roles r WHERE NOT r.rolsuper ORDER BY r.rolname LIMIT 6) w)"
    )]
    public void The_check_accepts_the_allowed_forms(string sql) =>
        Assert.Empty(SqlRules.Check(sql, "postgis", _none, new HashSet<string> { "state" }));

    /// <summary>One wrong form for each rule. The finding must name the rule, so the right check caught it.</summary>
    [Theory]
    [InlineData("SELECT count(*) FROM \"osm\".\"roads\" AS t", "call:")]
    [InlineData("SELECT \"public\".f(1)", "call:")]
    [InlineData("SELECT k(1)", "call:")]
    [InlineData("SELECT 1 WHERE a = b", "operator:")]
    [InlineData("SELECT a OPERATOR(=) b", "operator:")]
    [InlineData("SELECT a OPERATOR(public.=) b", "operator:")]
    [InlineData("SELECT a || 'x'", "operator:")]
    [InlineData("SELECT 1 WHERE a IN (1, 2)", "hidden operator:")]
    [InlineData("SELECT 1 WHERE a IN (SELECT 1)", "hidden operator:")]
    [InlineData("SELECT 1 WHERE NOT a IN ($1)", "hidden operator:")]
    [InlineData("SELECT 1 WHERE a LIKE $1", "hidden operator:")]
    [InlineData("SELECT 1 WHERE a ILIKE $1", "hidden operator:")]
    [InlineData("SELECT 1 WHERE a BETWEEN 1 AND 2", "hidden operator:")]
    [InlineData("SELECT 1 WHERE a IS DISTINCT FROM b", "hidden operator:")]
    [InlineData("SELECT 1 WHERE a IS NOT DISTINCT FROM b", "hidden operator:")]
    [InlineData("SELECT NULLIF(a, b)", "hidden operator:")]
    [InlineData("SELECT 1 WHERE a SIMILAR TO $1", "hidden operator:")]
    [InlineData("SELECT CASE a WHEN 1 THEN 2 END", "hidden operator:")]
    [InlineData("SELECT 1 FROM \"s\".\"a\" JOIN \"s\".\"b\" USING (id)", "hidden operator:")]
    [InlineData("SELECT 1 FROM \"s\".\"a\" ORDER BY x USING OPERATOR(pg_catalog.<)", "hidden operator:")]
    [InlineData("SELECT 1 FROM \"s\".\"a\" NATURAL JOIN \"s\".\"b\"", "hidden operator:")]
    [InlineData("SELECT OPERATOR(pg_catalog.-) a", "hidden operator:")]
    [InlineData("SELECT 1 WHERE (- a) OPERATOR(pg_catalog.=) 1", "hidden operator:")]
    [InlineData("SELECT a OPERATOR(pg_catalog.+) b OPERATOR(pg_catalog.=) c", "precedence:")]
    [InlineData("SELECT 'x'::text", "type:")]
    [InlineData("SELECT ARRAY[]::\"char\"[]", "type:")]
    [InlineData("SELECT \"geom\"::\"public\".geometry", "type:")]
    [InlineData("SELECT date '2026-12-31'", "type:")]
    [InlineData("SELECT \"postgis\".ST_AsTWKB(\"geom\"::\"postgis\".geometry, $1)", "PostGIS:")]
    [InlineData("SELECT \"postgis\".ST_MakeEnvelope(1.5, $2, $3, $4, 0)", "PostGIS:")]
    [InlineData("SELECT \"postgis\".ST_MakeEnvelope('-1e38', $2, $3, $4, 0)", "PostGIS:")]
    [InlineData("SELECT \"postgis\".ST_SetSRID(\"geom\"::\"postgis\".geometry, NULL)", "PostGIS:")]
    [InlineData("SELECT \"postgis\".ST_AsBinary(\"geom\")", "PostGIS:")]
    [InlineData("SELECT \"postgis\".ST_AsBinary(CASE WHEN true THEN \"geom\" END)", "PostGIS:")]
    [InlineData("SELECT \"postgis\".ST_AsBinary(\"geom\"::pg_catalog.text)", "PostGIS:")]
    [InlineData("SELECT \"postgis\".ST_XMin(\"postgis\".ST_Extent(\"geom\"::\"postgis\".geometry))", "PostGIS:")]
    [InlineData("SELECT \"postgis\".postgis_typmod_srid(1)", "PostGIS:")]
    [InlineData("SELECT pg_catalog.st_srid(\"geom\"::\"postgis\".geometry)", "PostGIS:")]
    [InlineData(
        "SELECT 1 WHERE \"geom\" OPERATOR(\"postgis\".&&) \"postgis\".ST_MakeEnvelope($1, $2, $3, $4, 0)",
        "PostGIS:"
    )]
    [InlineData(
        "SELECT 1 WHERE \"geom\"::\"postgis\".geometry OPERATOR(\"postgis\".~) \"geom\"::\"postgis\".geometry",
        "PostGIS:"
    )]
    [InlineData("SELECT s.name FROM pg_settings s", "relation:")]
    [InlineData("SELECT 1 FROM pg_catalog.pg_class c JOIN pg_namespace n ON true", "relation:")]
    [InlineData("SELECT 1 WHERE x OPERATOR(pg_catalog.>) -1", "negative number:")]
    [InlineData("SELECT \"state\"::pg_catalog.text", "text cast:")]
    [InlineData("SELECT t.\"state\"::text FROM \"osm\".\"roads\" AS t", "text cast:")]
    [InlineData("SELECT pg_catalog.format('%s', \"state\")", "text form:")]
    [InlineData("SET search_path = public", "SET:")]
    [InlineData("SET LOCAL search_path = pg_catalog, \"postgis\", pg_temp", "SET:")]
    [InlineData("BEGIN READ ONLY; SET LOCAL statement_timeout = 0; COMMIT", "SET:")]
    [InlineData("BEGIN READ ONLY; SET LOCAL search_path = \"postgis\", pg_catalog, pg_temp; COMMIT", "SET:")]
    [InlineData("SELECT pg_catalog.set_config('search_path', 'public', true)", "SET:")]
    [InlineData("RESET search_path", "SET:")]
    [InlineData("BEGIN; SELECT 1; COMMIT", "transaction:")]
    public void The_check_finds_each_forbidden_form(string sql, string rule)
    {
        var found = SqlRules.Check(sql, "postgis", _none, new HashSet<string> { "state" });

        Assert.Contains(found, f => f.StartsWith(rule, StringComparison.Ordinal));
    }

    /// <summary>
    /// The key of a map is made text in the statement. An enum key, also through domains, goes through the output
    /// function of enums, which needs no guard for NULL. Every other key outside pg_catalog, here citext, keeps format.
    /// </summary>
    [Theory]
    [InlineData("postgis", GeometryEncoding.Twkb)]
    [InlineData(Quoted, GeometryEncoding.Wkb)]
    public void A_map_key_of_an_enum_is_written_by_the_output_function_of_enums(
        string schema,
        GeometryEncoding transfer
    )
    {
        var enumKey = MapSql(schema, transfer, "state");
        var otherKey = MapSql(schema, transfer, "label");

        Assert.Contains("pg_catalog.textin(pg_catalog.enum_out(\"state\"))", enumKey, StringComparison.Ordinal);
        Assert.DoesNotContain("format", enumKey, StringComparison.Ordinal);
        Assert.Contains(
            "CASE WHEN \"label\" IS NULL THEN NULL ELSE pg_catalog.format('%s', \"label\") END",
            otherKey,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("enum_out", otherKey, StringComparison.Ordinal);
    }

    /// <summary>The output function of enums does not take a domain over an enum, so such a key keeps format.</summary>
    [Theory]
    [InlineData("postgis", GeometryEncoding.Twkb)]
    [InlineData(Quoted, GeometryEncoding.Wkb)]
    public void A_map_key_of_a_domain_over_an_enum_keeps_format(string schema, GeometryEncoding transfer)
    {
        var domainKey = MapSql(schema, transfer, "felt");

        Assert.Contains(
            "CASE WHEN \"felt\" IS NULL THEN NULL ELSE pg_catalog.format('%s', \"felt\") END",
            domainKey,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("enum_out", domainKey, StringComparison.Ordinal);
    }

    /// <summary>A map of one key column, with no filter and no rule, so that only the key mentions the column.</summary>
    private static string MapSql(string schema, GeometryEncoding transfer, string column) =>
        MapQuery
            .Build(
                Layers.Query(
                    Layers.Layer("osm.roads"),
                    new(new ClosedFormProjection().Resolve("EPSG:3857"), null, [column], true, 5000, null, null, [], [])
                ),
                Table(schema, "LINESTRING", false, 3857, TableKind.Table),
                transfer
            )!
            .Sql;

    [Theory]
    [InlineData("state")]
    [InlineData("label")]
    public void The_check_refuses_a_text_cast_on_a_key_outside_pg_catalog(string column)
    {
        var found = SqlRules.Check(
            $"SELECT \"{column}\"::pg_catalog.text FROM \"osm\".\"roads\" AS t",
            "postgis",
            _none,
            new HashSet<string> { "state", "label" }
        );

        Assert.Contains(found, f => f.StartsWith("text cast:", StringComparison.Ordinal));
    }
}
