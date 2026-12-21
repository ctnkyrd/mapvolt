SELECT "postgis".ST_AsTWKB("geom"::"postgis".geometry, $1, NULL::pg_catalog.int4, NULL::pg_catalog.int4, NULL::pg_catalog.bool, NULL::pg_catalog.bool),
       CASE WHEN ("lanes" OPERATOR(pg_catalog.>=) $2 AND "lanes" OPERATOR(pg_catalog.<) $3 AND "width" OPERATOR(pg_catalog.<>) $4) THEN 0 WHEN "class" IS NULL THEN 1 END,
       "id"
FROM "osm"."roads" AS t
WHERE "geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($5, $6, $7, $8, 0)
  AND (("lanes" OPERATOR(pg_catalog.>=) $9 AND "lanes" OPERATOR(pg_catalog.<) $10 AND "width" OPERATOR(pg_catalog.<>) $11) OR "class" IS NULL)

-- $1 Integer: 1
-- $2 Bigint: 2
-- $3 Bigint: 5
-- $4 Real: 0.1
-- $5 Double: 3225000
-- $6 Double: 5010000
-- $7 Double: 3230000
-- $8 Double: 5012500
-- $9 Bigint: 2
-- $10 Bigint: 5
-- $11 Real: 0.1
-- sort key: Integer
