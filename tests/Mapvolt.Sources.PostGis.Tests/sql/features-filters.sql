SELECT "postgis".ST_AsBinary("geom"::"postgis".geometry),
       0,
       "id"::pg_catalog.text,
       "class"::pg_catalog.text
FROM "osm"."roads" AS t
WHERE ("tunnel" OPERATOR(pg_catalog.=) $1)
  AND (("lanes" OPERATOR(pg_catalog.>=) $2 AND "lanes" OPERATOR(pg_catalog.<) $3))
  AND ("geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($4, $5, $6, $7, 3857) AND "geom"::"postgis".geometry OPERATOR("postgis".@) "postgis".ST_MakeEnvelope('-1e38'::pg_catalog.float8, '-1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, 3857) AND "postgis".ST_Intersects("geom"::"postgis".geometry, "postgis".ST_Envelope("postgis".ST_MakeEnvelope($4, $5, $6, $7, 3857))))
ORDER BY t."id"
LIMIT $8 OFFSET $9

-- $1 Boolean: False
-- $2 Bigint: 2
-- $3 Bigint: 5
-- $4 Double: 3225000
-- $5 Double: 5010000
-- $6 Double: 3230000
-- $7 Double: 5012500
-- $8 Bigint: 1000
-- $9 Bigint: 2000
