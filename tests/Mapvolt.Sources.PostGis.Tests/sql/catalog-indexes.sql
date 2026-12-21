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
