SELECT pg_catalog.count(*)::pg_catalog.text
FROM "osm"."roads" AS t
WHERE (("class"::pg_catalog.text OPERATOR(pg_catalog.~~) $1 AND CASE WHEN "state" IS NULL THEN NULL ELSE pg_catalog.format('%s', "state") END OPERATOR(pg_catalog.~~*) $2 AND "code"::pg_catalog.text OPERATOR(pg_catalog.~~) $3))

-- $1 Text: a\_b%'; DROP TABLE roads; --
-- $2 Text: op_n
-- $3 Text: a0ee%
