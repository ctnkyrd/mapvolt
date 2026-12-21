SELECT "postgis".ST_AsBinary("geom"::"postgis".geometry),
       0,
       "id"::pg_catalog.text,
       "class"::pg_catalog.text
FROM "osm"."roads" AS t
WHERE true
ORDER BY t."id"
LIMIT $1 OFFSET $2

-- $1 Bigint: 1000
-- $2 Bigint: 2000
