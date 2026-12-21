SELECT COALESCE(pg_catalog.bool_and(EXISTS (
  SELECT FROM pg_catalog.pg_index i
  JOIN pg_catalog.pg_class c ON c.oid OPERATOR(pg_catalog.=) i.indexrelid
  JOIN pg_catalog.pg_am m ON m.oid OPERATOR(pg_catalog.=) c.relam
  JOIN pg_catalog.pg_attribute a ON a.attrelid OPERATOR(pg_catalog.=) i.indrelid AND a.attnum OPERATOR(pg_catalog.=) i.indkey[0]
  WHERE i.indrelid OPERATOR(pg_catalog.=) p.relid AND i.indisvalid AND a.attname OPERATOR(pg_catalog.=) $2 AND m.amname OPERATOR(pg_catalog.=) ANY ('{gist,spgist,brin}'::pg_catalog.name[])
)), false)
FROM pg_catalog.pg_partition_tree($1) p
WHERE p.isleaf
