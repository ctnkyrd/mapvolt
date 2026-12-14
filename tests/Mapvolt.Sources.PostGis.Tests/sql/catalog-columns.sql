WITH RECURSIVE base AS (
  SELECT a.attnum, a.attname, a.attnotnull, a.atttypid AS typid, a.atttypmod AS typmod
  FROM pg_catalog.pg_attribute a
  WHERE a.attrelid = $1 AND a.attnum > 0 AND NOT a.attisdropped
  UNION ALL
  SELECT b.attnum, b.attname, b.attnotnull, t.typbasetype, t.typtypmod
  FROM base b
  JOIN pg_catalog.pg_type t ON t.oid = b.typid
  WHERE t.typtype = 'd'
)
SELECT b.attname::text, b.attnotnull, t.typname::text, t.typtype::text,
       CASE WHEN t.typname = 'geometry' THEN postgis_typmod_type(b.typmod) END,
       CASE WHEN t.typname = 'geometry' THEN postgis_typmod_srid(b.typmod) END,
       CASE WHEN t.typname = 'geometry' THEN postgis_typmod_dims(b.typmod) END,
       b.typmod
FROM base b
JOIN pg_catalog.pg_type t ON t.oid = b.typid
WHERE t.typtype <> 'd'
ORDER BY b.attnum
