using System.Collections.Immutable;

namespace Mapvolt.Sources.PostGis.Tables;

/// <summary>Fixed questions to the catalogs. Compared with the files under tests/.../sql like all other SQL.</summary>
internal static class CatalogSql
{
    /// <summary>$1 name, $2 schema or NULL: then the first match in the search path.</summary>
    public const string Table = """
        SELECT c.oid, n.nspname::text, c.relkind::text, c.reltuples::float8,
               EXISTS (SELECT FROM pg_catalog.pg_inherits i WHERE i.inhparent = c.oid)
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relname = $1
          AND c.relkind IN ('r', 'p', 'f', 'v', 'm')
          AND (n.nspname = $2 OR ($2 IS NULL AND n.nspname = ANY (current_schemas(false))))
        ORDER BY array_position(current_schemas(false), n.nspname)
        LIMIT 1
        """;

    /// <summary>$1 table. Domains are followed to the type they are made of.</summary>
    public const string Columns = """
        WITH RECURSIVE base AS (
          SELECT a.attnum, a.attname, a.attnotnull, a.atttypid AS typid, a.atttypmod AS typmod, a.attcollation AS collation
          FROM pg_catalog.pg_attribute a
          WHERE a.attrelid = $1 AND a.attnum > 0 AND NOT a.attisdropped
          UNION ALL
          SELECT b.attnum, b.attname, b.attnotnull, t.typbasetype, t.typtypmod, b.collation
          FROM base b
          JOIN pg_catalog.pg_type t ON t.oid = b.typid
          WHERE t.typtype = 'd'
        )
        SELECT b.attname::text, b.attnotnull, t.typname::text, t.typtype::text,
               CASE WHEN t.typname = 'geometry' AND t.typtype = 'b' THEN postgis_typmod_type(b.typmod) END,
               CASE WHEN t.typname = 'geometry' AND t.typtype = 'b' THEN postgis_typmod_srid(b.typmod) END,
               CASE WHEN t.typname = 'geometry' AND t.typtype = 'b' THEN postgis_typmod_dims(b.typmod) END,
               b.typmod,
               COALESCE(NOT co.collisdeterministic, false),
               t.typnamespace OPERATOR(pg_catalog.=) 'pg_catalog'::pg_catalog.regnamespace
        FROM base b
        JOIN pg_catalog.pg_type t ON t.oid = b.typid
        LEFT JOIN pg_catalog.pg_collation co ON co.oid = b.collation
        WHERE t.typtype <> 'd'
        ORDER BY b.attnum
        """;

    /// <summary>
    /// $1 table. Unique means: no condition, no expression, checked at once. The third value says that no column
    /// can be NULL; in a materialised view it is always false, because such columns carry no constraints.
    /// </summary>
    public const string Indexes = """
        SELECT i.indisunique AND i.indimmediate AND i.indpred IS NULL
                 AND count(a.attnum) = i.indnkeyatts,
               m.amname IN ('gist', 'spgist', 'brin') AND i.indpred IS NULL,
               coalesce(bool_and(a.attnotnull), false),
               coalesce(array_agg(a.attname::text ORDER BY k.position) FILTER (WHERE a.attnum IS NOT NULL), ARRAY[]::text[])
        FROM pg_catalog.pg_index i
        JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
        JOIN pg_catalog.pg_am m ON m.oid = c.relam
        CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY k(attnum, position)
        LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum AND k.attnum > 0
        WHERE i.indrelid = $1 AND i.indisvalid AND k.position <= i.indnkeyatts
        GROUP BY i.indexrelid, i.indisprimary, i.indisunique, i.indimmediate, i.indpred IS NULL, i.indnkeyatts, m.amname
        ORDER BY i.indisprimary DESC, i.indnkeyatts, i.indexrelid
        """;

    /// <summary>$1 partitioned table, $2 geometry column.</summary>
    public const string PartitionsWithSpatialIndex = """
        SELECT coalesce(bool_and(EXISTS (
          SELECT FROM pg_catalog.pg_index i
          JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
          JOIN pg_catalog.pg_am m ON m.oid = c.relam
          JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
          WHERE i.indrelid = p.relid AND i.indisvalid AND a.attname = $2 AND m.amname IN ('gist', 'spgist', 'brin')
        )), false)
        FROM pg_catalog.pg_partition_tree($1) p
        WHERE p.isleaf
        """;

    /// <summary>
    /// $1 table. The columns that the user may not read. Also <c>ctid</c>, the place of a row, which a map of a table
    /// without a key reads: rights on single columns do not cover it. A view has none.
    /// </summary>
    public const string UnreadableColumns = """
        SELECT a.attname::text
        FROM pg_catalog.pg_attribute a
        WHERE a.attrelid = $1 AND NOT a.attisdropped AND (a.attnum > 0 OR a.attname = 'ctid')
          AND NOT pg_catalog.has_column_privilege(a.attrelid, a.attnum, 'SELECT')
        ORDER BY a.attnum
        """;

    /// <summary>$1 schema, $2 table, $3 column. NULL without statistics.</summary>
    public const string EstimatedExtent = """
        SELECT ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e)
        FROM (SELECT ST_EstimatedExtent($1, $2, $3) AS e) s
        """;

    /// <summary>
    /// $1 the schema of the geometry type. Whether every role may create objects in it, and up to six roles outside the
    /// trust boundary that may. Not written yet.
    /// </summary>
    public const string SchemaWriters = "";

    /// <summary>
    /// The commands of the one batch that runs <c>ST_EstimatedExtent</c> with the schema of PostGIS in its search path,
    /// in its own transaction. $1 schema, $2 table, $3 column. Not written yet.
    /// </summary>
    public static ImmutableArray<string> EstimatedExtentBatch(TableInfo table) => throw new NotImplementedException();

    /// <summary>
    /// Plans the columns that the layer reads, and names the schema of PostGIS once. It reads no row. Not written yet.
    /// </summary>
    public static string PlanColumns(TableInfo table, IReadOnlyList<string> columns) =>
        throw new NotImplementedException();

    public static string EstimateRows(TableInfo table) => $"EXPLAIN (FORMAT JSON) SELECT 1 FROM {table.QuotedName}";

    /// <summary>Plans the order of a page, which fails if the type of a column has none. It reads no row.</summary>
    public static string KeyOrder(TableInfo table, ImmutableArray<string> key) =>
        $"EXPLAIN SELECT 1 {table.From(key)} {table.OrderBy(key)}";

    public static string SampleSrids(TableInfo table)
    {
        var column = SqlName.Quote(table.GeometryColumn.Name);
        return $"""
            SELECT coalesce(array_agg(DISTINCT srid), ARRAY[]::int4[])
            FROM (SELECT ST_SRID({column}) AS srid FROM {table.QuotedName} WHERE {column} IS NOT NULL LIMIT 1000) s
            """;
    }

    /// <summary>Fast, because a B-tree finds NULL like any other value.</summary>
    public static string HasNull(TableInfo table, IEnumerable<string> columns) =>
        $"SELECT EXISTS (SELECT FROM {table.QuotedName} WHERE "
        + string.Join(" OR ", columns.Select(column => SqlName.Quote(column) + " IS NULL"))
        + ")";

    public static string ExactExtent(TableInfo table) => $"""
        SELECT ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e)
        FROM (SELECT ST_Extent({SqlName.Quote(table.GeometryColumn.Name)}) AS e FROM {table.QuotedName}) s
        """;
}
