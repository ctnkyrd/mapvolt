SELECT "postgis".ST_AsBinary("geom"::"postgis".geometry),
       0,
       "id"::pg_catalog.text
FROM "osm"."roads" AS t
WHERE (NOT (("geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($1, $2, $3, $4, 0) AND "geom"::"postgis".geometry OPERATOR("postgis".@) "postgis".ST_MakeEnvelope('-1e38'::pg_catalog.float8, '-1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, 0) AND "postgis".ST_Intersects("postgis".ST_SetSRID("geom"::"postgis".geometry, 0), "postgis".ST_Envelope("postgis".ST_MakeEnvelope($1, $2, $3, $4, 0))))))
  AND ("geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($5, $6, $7, $8, 0) AND "geom"::"postgis".geometry OPERATOR("postgis".@) "postgis".ST_MakeEnvelope('-1e38'::pg_catalog.float8, '-1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, 0) AND "postgis".ST_Intersects("postgis".ST_SetSRID("geom"::"postgis".geometry, 0), "postgis".ST_Envelope("postgis".ST_MakeEnvelope($5, $6, $7, $8, 0))))
ORDER BY t."id"
LIMIT $9 OFFSET $10

-- $1 Double: 1
-- $2 Double: 2
-- $3 Double: 3
-- $4 Double: 4
-- $5 Double: 3225000
-- $6 Double: 5010000
-- $7 Double: 3230000
-- $8 Double: 5012500
-- $9 Bigint: 1000
-- $10 Bigint: 2000
