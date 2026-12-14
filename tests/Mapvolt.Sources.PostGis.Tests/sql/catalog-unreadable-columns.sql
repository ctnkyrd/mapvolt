SELECT a.attname::text
FROM pg_catalog.pg_attribute a
WHERE a.attrelid = $1 AND NOT a.attisdropped AND (a.attnum > 0 OR a.attname = 'ctid')
  AND NOT pg_catalog.has_column_privilege(a.attrelid, a.attnum, 'SELECT')
ORDER BY a.attnum
