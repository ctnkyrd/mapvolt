SELECT coalesce(bool_and(EXISTS (
  SELECT FROM pg_catalog.pg_index i
  JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
  JOIN pg_catalog.pg_am m ON m.oid = c.relam
  JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
  WHERE i.indrelid = p.relid AND i.indisvalid AND a.attname = $2 AND m.amname IN ('gist', 'spgist', 'brin')
)), false)
FROM pg_catalog.pg_partition_tree($1) p
WHERE p.isleaf
