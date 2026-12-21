SELECT "postgis".ST_AsTWKB("geom"::"postgis".geometry, $1, NULL::pg_catalog.int4, NULL::pg_catalog.int4, NULL::pg_catalog.bool, NULL::pg_catalog.bool),
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom" IS NOT NULL

-- $1 Integer: 1
-- sort key: Integer
