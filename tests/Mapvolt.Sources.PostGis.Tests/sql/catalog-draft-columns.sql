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
  AND c.relkind OPERATOR(pg_catalog.=) ANY ('{r,p,f,v,m}'::pg_catalog."char"[]) AND NOT c.relispartition
  AND n.nspname OPERATOR(pg_catalog.<>) 'information_schema'
  AND NOT pg_catalog.starts_with(n.nspname::pg_catalog.text, 'pg_')
  AND ($1 IS NULL OR n.nspname OPERATOR(pg_catalog.=) $1)
  AND NOT EXISTS (SELECT FROM pg_catalog.pg_depend d
                  WHERE d.classid OPERATOR(pg_catalog.=) 'pg_catalog.pg_class'::pg_catalog.regclass
                    AND d.objid OPERATOR(pg_catalog.=) c.oid AND d.deptype OPERATOR(pg_catalog.=) 'e')
ORDER BY n.nspname, c.relname, a.attnum
LIMIT 20001
