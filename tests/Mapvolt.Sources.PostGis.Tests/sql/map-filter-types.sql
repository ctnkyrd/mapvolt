SELECT "postgis".ST_AsTWKB("geom"::"postgis".geometry, $1, NULL::pg_catalog.int4, NULL::pg_catalog.int4, NULL::pg_catalog.bool, NULL::pg_catalog.bool),
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($2, $3, $4, $5, 0)
  AND (("lanes" OPERATOR(pg_catalog.>=) $6 AND "lanes" OPERATOR(pg_catalog.<) $7 AND "width" OPERATOR(pg_catalog.<>) $8) AND "built" OPERATOR(pg_catalog.<=) $9 AND CASE WHEN "state" IS NULL THEN NULL ELSE pg_catalog.format('%s', "state") END OPERATOR(pg_catalog.=) $10 AND "a ""b""" OPERATOR(pg_catalog.>) $11 AND "lanes" OPERATOR(pg_catalog.=) ANY ($12))

-- $1 Integer: 1
-- $2 Double: 3225000
-- $3 Double: 5010000
-- $4 Double: 3230000
-- $5 Double: 5012500
-- $6 Bigint: 2
-- $7 Bigint: 5
-- $8 Real: 0.1
-- $9 Date: 9861
-- $10 Text: open
-- $11 Text: '; DROP TABLE roads; --
-- $12 Bigint[]: 1, 2
-- sort key: Integer
