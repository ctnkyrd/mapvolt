SELECT pg_catalog.count(*)::pg_catalog.text
FROM "osm"."roads" AS t
WHERE (NOT ("lanes" OPERATOR(pg_catalog.=) $1))

-- $1 Bigint: 2
