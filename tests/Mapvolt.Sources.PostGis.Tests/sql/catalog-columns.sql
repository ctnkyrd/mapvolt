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
