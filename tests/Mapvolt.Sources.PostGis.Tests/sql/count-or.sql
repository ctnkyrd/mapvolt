SELECT pg_catalog.count(*)::pg_catalog.text
FROM "osm"."roads" AS t
WHERE (("class" OPERATOR(pg_catalog.=) $1 OR "lanes" IS NULL))

-- $1 Text: motorway
