SELECT "postgis".ST_AsTWKB("geom"::"postgis".geometry, $1, NULL::pg_catalog.int4, NULL::pg_catalog.int4, NULL::pg_catalog.bool, NULL::pg_catalog.bool),
       0,
       pg_catalog.textin(pg_catalog.enum_out("state"))
FROM "osm"."roads" AS t
WHERE "geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($2, $3, $4, $5, 0)

-- $1 Integer: 1
-- $2 Double: 3225000
-- $3 Double: 5010000
-- $4 Double: 3230000
-- $5 Double: 5012500
-- sort key: Text
