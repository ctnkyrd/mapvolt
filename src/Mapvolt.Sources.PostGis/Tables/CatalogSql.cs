using System.Collections.Immutable;

namespace Mapvolt.Sources.PostGis.Tables;

/// <summary>
/// Fixed questions to the catalogs. Compared with the files under tests/.../sql like all other SQL. Every function,
/// operator, type and relation names its schema: <c>pg_catalog</c>, or the schema of the geometry type for PostGIS.
/// </summary>
internal static class CatalogSql
{
    /// <summary>$1 name, $2 schema. A name without a schema is refused before this runs.</summary>
    public const string Table = """
        SELECT c.oid, n.nspname::pg_catalog.text, c.relkind::pg_catalog.text, c.reltuples::pg_catalog.float8,
               EXISTS (SELECT FROM pg_catalog.pg_inherits i WHERE i.inhparent OPERATOR(pg_catalog.=) c.oid)
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) c.relnamespace
        WHERE c.relname OPERATOR(pg_catalog.=) $1
          AND c.relkind OPERATOR(pg_catalog.=) ANY ('{r,p,f,v,m}'::pg_catalog."char"[])
          AND n.nspname OPERATOR(pg_catalog.=) $2
        """;

    /// <summary>
    /// $1 table. Domains are followed to the type they are made of. The type modifier is decoded in C#, so no function
    /// of PostGIS is called. Then the schema of the type, which for geometry holds PostGIS, and whether the declared type
    /// is a domain.
    /// </summary>
    public const string Columns = """
        WITH RECURSIVE base AS (
          SELECT a.attnum, a.attname, a.attnotnull, a.atttypid AS typid, a.atttypmod AS typmod, a.attcollation AS collation,
                 a.atttypid AS declared
          FROM pg_catalog.pg_attribute a
          WHERE a.attrelid OPERATOR(pg_catalog.=) $1 AND a.attnum OPERATOR(pg_catalog.>) 0 AND NOT a.attisdropped
          UNION ALL
          SELECT b.attnum, b.attname, b.attnotnull, t.typbasetype, t.typtypmod, b.collation, b.declared
          FROM base b
          JOIN pg_catalog.pg_type t ON t.oid OPERATOR(pg_catalog.=) b.typid
          WHERE t.typtype OPERATOR(pg_catalog.=) 'd'
        )
        SELECT b.attname::pg_catalog.text, b.attnotnull, t.typname::pg_catalog.text, t.typtype::pg_catalog.text,
               b.typmod,
               COALESCE(NOT co.collisdeterministic, false),
               t.typnamespace OPERATOR(pg_catalog.=) 'pg_catalog'::pg_catalog.regnamespace,
               n.nspname::pg_catalog.text,
               b.declared OPERATOR(pg_catalog.<>) b.typid
        FROM base b
        JOIN pg_catalog.pg_type t ON t.oid OPERATOR(pg_catalog.=) b.typid
        JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) t.typnamespace
        LEFT JOIN pg_catalog.pg_collation co ON co.oid OPERATOR(pg_catalog.=) b.collation
        WHERE t.typtype OPERATOR(pg_catalog.<>) 'd'
        ORDER BY b.attnum
        """;

    /// <summary>
    /// $1 table. Unique means: no condition, no expression, checked at once. The third value says that no column
    /// can be NULL; in a materialised view it is always false, because such columns carry no constraints.
    /// </summary>
    public const string Indexes = """
        SELECT i.indisunique AND i.indimmediate AND i.indpred IS NULL
                 AND pg_catalog.count(a.attnum) OPERATOR(pg_catalog.=) i.indnkeyatts,
               m.amname OPERATOR(pg_catalog.=) ANY ('{gist,spgist,brin}'::pg_catalog.name[]) AND i.indpred IS NULL,
               COALESCE(pg_catalog.bool_and(a.attnotnull), false),
               COALESCE(pg_catalog.array_agg(a.attname::pg_catalog.text ORDER BY k.position) FILTER (WHERE a.attnum IS NOT NULL), ARRAY[]::pg_catalog.text[])
        FROM pg_catalog.pg_index i
        JOIN pg_catalog.pg_class c ON c.oid OPERATOR(pg_catalog.=) i.indexrelid
        JOIN pg_catalog.pg_am m ON m.oid OPERATOR(pg_catalog.=) c.relam
        CROSS JOIN LATERAL pg_catalog.unnest(i.indkey) WITH ORDINALITY k(attnum, position)
        LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid OPERATOR(pg_catalog.=) i.indrelid AND a.attnum OPERATOR(pg_catalog.=) k.attnum AND k.attnum OPERATOR(pg_catalog.>) 0
        WHERE i.indrelid OPERATOR(pg_catalog.=) $1 AND i.indisvalid AND k.position OPERATOR(pg_catalog.<=) i.indnkeyatts
        GROUP BY i.indexrelid, i.indisprimary, i.indisunique, i.indimmediate, i.indpred IS NULL, i.indnkeyatts, m.amname
        ORDER BY i.indisprimary DESC, i.indnkeyatts, i.indexrelid
        """;

    /// <summary>$1 partitioned table, $2 geometry column.</summary>
    public const string PartitionsWithSpatialIndex = """
        SELECT COALESCE(pg_catalog.bool_and(EXISTS (
          SELECT FROM pg_catalog.pg_index i
          JOIN pg_catalog.pg_class c ON c.oid OPERATOR(pg_catalog.=) i.indexrelid
          JOIN pg_catalog.pg_am m ON m.oid OPERATOR(pg_catalog.=) c.relam
          JOIN pg_catalog.pg_attribute a ON a.attrelid OPERATOR(pg_catalog.=) i.indrelid AND a.attnum OPERATOR(pg_catalog.=) i.indkey[0]
          WHERE i.indrelid OPERATOR(pg_catalog.=) p.relid AND i.indisvalid AND a.attname OPERATOR(pg_catalog.=) $2 AND m.amname OPERATOR(pg_catalog.=) ANY ('{gist,spgist,brin}'::pg_catalog.name[])
        )), false)
        FROM pg_catalog.pg_partition_tree($1) p
        WHERE p.isleaf
        """;

    /// <summary>
    /// $1 table. The columns that the user may not read. Also <c>ctid</c>, the place of a row, which a map of a table
    /// without a key reads: rights on single columns do not cover it. A view has none.
    /// </summary>
    public const string UnreadableColumns = """
        SELECT a.attname::pg_catalog.text
        FROM pg_catalog.pg_attribute a
        WHERE a.attrelid OPERATOR(pg_catalog.=) $1 AND NOT a.attisdropped AND (a.attnum OPERATOR(pg_catalog.>) 0 OR a.attname OPERATOR(pg_catalog.=) 'ctid')
          AND NOT pg_catalog.has_column_privilege(a.attrelid, a.attnum, 'SELECT')
        ORDER BY a.attnum
        """;

    /// <summary>
    /// $1 the schema of the geometry type. Whether every role may create objects in it, and up to six roles outside the
    /// trust boundary that may: the owner of the schema and the members of its role are left out.
    /// </summary>
    public const string SchemaWriters = """
        SELECT EXISTS (SELECT FROM pg_catalog.pg_namespace n
                       CROSS JOIN LATERAL pg_catalog.aclexplode(COALESCE(n.nspacl, pg_catalog.acldefault('n', n.nspowner))) a
                       WHERE n.nspname OPERATOR(pg_catalog.=) $1 AND a.grantee OPERATOR(pg_catalog.=) 0
                         AND a.privilege_type OPERATOR(pg_catalog.=) 'CREATE'),
               (SELECT pg_catalog.array_agg(w.name ORDER BY w.name) FROM (
                  SELECT r.rolname::pg_catalog.text AS name
                  FROM pg_catalog.pg_roles r CROSS JOIN pg_catalog.pg_namespace n
                  WHERE n.nspname OPERATOR(pg_catalog.=) $1 AND NOT r.rolsuper
                    AND pg_catalog.has_schema_privilege(r.oid, n.oid, 'CREATE')
                    AND NOT pg_catalog.pg_has_role(r.oid, n.nspowner, 'USAGE')
                  ORDER BY r.rolname LIMIT 6) w)
        """;

    /// <summary>
    /// The tables and views of a survey, c, in their schemas, n. $1 is a schema, or NULL for all. Left out: the schemas
    /// of the system and of sessions, partitions, and the members of extensions.
    /// </summary>
    private const string Surveyed = $"{OfTables} AND NOT c.relispartition\n  {InSchemas}";

    private const string OfTables = """c.relkind OPERATOR(pg_catalog.=) ANY ('{r,p,f,v,m}'::pg_catalog."char"[])""";

    private const string InSchemas = """
        AND n.nspname OPERATOR(pg_catalog.<>) 'information_schema'
          AND NOT pg_catalog.starts_with(n.nspname::pg_catalog.text, 'pg_')
          AND ($1 IS NULL OR n.nspname OPERATOR(pg_catalog.=) $1)
          AND NOT EXISTS (SELECT FROM pg_catalog.pg_depend d
                          WHERE d.classid OPERATOR(pg_catalog.=) 'pg_catalog.pg_class'::pg_catalog.regclass
                            AND d.objid OPERATOR(pg_catalog.=) c.oid AND d.deptype OPERATOR(pg_catalog.=) 'e')
        """;

    /// <summary>
    /// The first statement of a survey. $1 schema, or NULL. Whether the user is, or can become, a role that reaches
    /// outside the database; whether one that reads closed rows; whether the schema and PostGIS exist; the number of
    /// tables and views, and of partitions. The user of the session counts as well, because the code of a view can go
    /// back to it.
    /// </summary>
    public const string DraftCounts = $$"""
        SELECT EXISTS (SELECT FROM pg_catalog.pg_roles r
                       WHERE (r.rolsuper OR r.rolreplication
                              OR r.rolname OPERATOR(pg_catalog.=) ANY ('{pg_execute_server_program,pg_read_server_files,pg_write_server_files}'::pg_catalog.name[]))
                         AND (pg_catalog.pg_has_role(CURRENT_USER, r.oid, 'MEMBER')
                              OR pg_catalog.pg_has_role(SESSION_USER, r.oid, 'MEMBER'))),
               EXISTS (SELECT FROM pg_catalog.pg_roles r
                       WHERE (r.rolbypassrls
                              OR r.rolname OPERATOR(pg_catalog.=) ANY ('{pg_maintain,pg_read_all_data}'::pg_catalog.name[]))
                         AND (pg_catalog.pg_has_role(CURRENT_USER, r.oid, 'MEMBER')
                              OR pg_catalog.pg_has_role(SESSION_USER, r.oid, 'MEMBER'))),
               $1 IS NULL OR EXISTS (SELECT FROM pg_catalog.pg_namespace n WHERE n.nspname OPERATOR(pg_catalog.=) $1),
               EXISTS (SELECT FROM pg_catalog.pg_type t
                       WHERE t.typname OPERATOR(pg_catalog.=) 'geometry' AND t.typtype OPERATOR(pg_catalog.=) 'b'),
               (SELECT pg_catalog.count(*)
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) c.relnamespace
        WHERE {{Surveyed}}),
               (SELECT pg_catalog.count(*)
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) c.relnamespace
        WHERE {{OfTables}} AND c.relispartition
          {{InSchemas}})
        """;

    /// <summary>
    /// $1 schema, or NULL. The columns of type geometry and geography, also through domains: the domain next to the base
    /// type has the type modifier. Then the schema of PostGIS, whether the user may read the column, whether it has
    /// rights on single columns only, and row level security. One row more than a survey takes, so that it sees a cut.
    /// </summary>
    public const string DraftColumns = $$"""
        WITH RECURSIVE spatial AS (
          SELECT t.oid AS oid, t.typname AS base, n.nspname AS postgis, '-1'::pg_catalog.int4 AS typmod, false AS is_domain
          FROM pg_catalog.pg_type t
          JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) t.typnamespace
          WHERE t.typtype OPERATOR(pg_catalog.=) 'b'
            AND t.typname OPERATOR(pg_catalog.=) ANY ('{geography,geometry}'::pg_catalog.name[])
          UNION ALL
          SELECT d.oid, s.base, s.postgis, CASE WHEN s.is_domain THEN s.typmod ELSE d.typtypmod END, true
          FROM spatial s
          JOIN pg_catalog.pg_type d ON d.typbasetype OPERATOR(pg_catalog.=) s.oid
          WHERE d.typtype OPERATOR(pg_catalog.=) 'd'
        )
        SELECT n.nspname::pg_catalog.text, c.relname::pg_catalog.text, a.attname::pg_catalog.text,
               s.base::pg_catalog.text, s.postgis::pg_catalog.text,
               CASE WHEN s.is_domain THEN s.typmod ELSE a.atttypmod END,
               COALESCE(pg_catalog.has_schema_privilege(n.oid, 'USAGE')
                        AND pg_catalog.has_column_privilege(c.oid, a.attnum, 'SELECT'), false),
               COALESCE(pg_catalog.has_any_column_privilege(c.oid, 'SELECT')
                        AND NOT pg_catalog.has_table_privilege(c.oid, 'SELECT'), false),
               c.relrowsecurity
        FROM spatial s
        JOIN pg_catalog.pg_attribute a ON a.atttypid OPERATOR(pg_catalog.=) s.oid
        JOIN pg_catalog.pg_class c ON c.oid OPERATOR(pg_catalog.=) a.attrelid
        JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) c.relnamespace
        WHERE a.attnum OPERATOR(pg_catalog.>) 0 AND NOT a.attisdropped
          AND {{Surveyed}}
        ORDER BY n.nspname, c.relname, a.attnum
        LIMIT 20001
        """;

    /// <summary>
    /// The commands of the one batch that runs <c>ST_EstimatedExtent</c> with the schema of PostGIS in its search path,
    /// in its own transaction: PostGIS 3.7 finds its own type through the path there. $1 schema, $2 table, $3 column.
    /// The third command is the one with values. NULL without statistics.
    /// </summary>
    public static ImmutableArray<string> EstimatedExtentBatch(TableInfo table)
    {
        var postgis = PostGis(table);
        return
        [
            "BEGIN READ ONLY",
            $"SET LOCAL search_path = pg_catalog, {postgis}, pg_temp",
            $"""
            SELECT {Corners(postgis)}
            FROM (SELECT {postgis}.ST_EstimatedExtent($1, $2, $3) AS e) s
            """,
            "COMMIT",
        ];
    }

    /// <summary>
    /// Plans the columns that the layer reads, and names the schema of PostGIS once, so that a missing right on it or a
    /// function that fails in a view shows here. It reads no row.
    /// </summary>
    public static string PlanColumns(TableInfo table, IReadOnlyList<string> columns)
    {
        var postgis = PostGis(table);
        var named = string.Concat(columns.Select(column => SqlName.Quote(column) + ", "));
        return $"EXPLAIN SELECT {named}{postgis}.ST_AsBinary({Geometry(table)}) FROM {table.QuotedName}";
    }

    /// <summary>
    /// Plans a read of the table, which also checks the right to read. The LIMIT never cuts. It puts a node without a
    /// name on the first line: the name of a table can hold a line end and false numbers.
    /// </summary>
    public static string EstimateRows(TableInfo table) =>
        $"EXPLAIN SELECT 1 FROM {table.QuotedName} LIMIT {long.MaxValue}";

    /// <summary>Plans the order of a page, which fails if the type of a column has none. It reads no row.</summary>
    public static string KeyOrder(TableInfo table, ImmutableArray<string> key) =>
        $"EXPLAIN SELECT 1 {table.From(key)} {table.OrderBy(key)}";

    public static string SampleSrids(TableInfo table)
    {
        var column = SqlName.Quote(table.GeometryColumn.Name);
        return $"""
            SELECT COALESCE(pg_catalog.array_agg(DISTINCT srid), ARRAY[]::pg_catalog.int4[])
            FROM (SELECT {PostGis(table)}.ST_SRID({Geometry(
                table
            )}) AS srid FROM {table.QuotedName} WHERE {column} IS NOT NULL LIMIT 1000) s
            """;
    }

    /// <summary>
    /// $1 the SRID. What the number means: PostGIS takes any row, and other programs add their own. At most one row,
    /// because the SRID is the primary key.
    /// </summary>
    public static string SridAuthority(TableInfo table) => $"""
        SELECT s.auth_name::pg_catalog.text, s.auth_srid::pg_catalog.int4
        FROM {PostGis(table)}.spatial_ref_sys AS s
        WHERE s.srid OPERATOR(pg_catalog.=) $1::pg_catalog.int4
        """;

    /// <summary>Fast, because a B-tree finds NULL like any other value.</summary>
    public static string HasNull(TableInfo table, IEnumerable<string> columns) =>
        $"SELECT EXISTS (SELECT FROM {table.QuotedName} WHERE "
        + string.Join(" OR ", columns.Select(column => SqlName.Quote(column) + " IS NULL"))
        + ")";

    public static string ExactExtent(TableInfo table)
    {
        var postgis = PostGis(table);
        return $"""
            SELECT {Corners(postgis)}
            FROM (SELECT {postgis}.ST_Extent({Geometry(table)}) AS e FROM {table.QuotedName}) s
            """;
    }

    private static string PostGis(TableInfo table) => SqlName.Quote(table.GeometryColumn.Geometry!.Schema);

    /// <summary>
    /// Cast to the type of PostGIS itself: for a domain over geometry, a function made for the domain would be chosen.
    /// </summary>
    private static string Geometry(TableInfo table) =>
        $"{SqlName.Quote(table.GeometryColumn.Name)}::{PostGis(table)}.geometry";

    /// <summary>The corners of the box <c>e</c>, made a box3d, the one type that these functions take.</summary>
    private static string Corners(string postgis) =>
        string.Join(
            ", ",
            new[] { "XMin", "YMin", "XMax", "YMax" }.Select(c => $"{postgis}.ST_{c}(e::{postgis}.box3d)")
        );
}
