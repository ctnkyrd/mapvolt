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
