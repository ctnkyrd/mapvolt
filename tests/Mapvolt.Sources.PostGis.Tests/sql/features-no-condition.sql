SELECT ST_AsBinary("geom"),
       0,
       "id"::text,
       "class"::text
FROM "osm"."roads" AS t
WHERE true
ORDER BY t."id"
LIMIT $1 OFFSET $2

-- $1 Bigint: 1000
-- $2 Bigint: 2000
