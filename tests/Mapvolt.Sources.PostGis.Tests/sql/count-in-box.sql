SELECT pg_catalog.count(*)::pg_catalog.text
FROM "osm"."roads" AS t
WHERE (("geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($1, $2, $3, $4, 3857) AND "geom"::"postgis".geometry OPERATOR("postgis".@) "postgis".ST_MakeEnvelope('-1e38'::pg_catalog.float8, '-1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, 3857) AND "postgis".ST_Intersects("geom"::"postgis".geometry, "postgis".ST_Envelope("postgis".ST_MakeEnvelope($1, $2, $3, $4, 3857)))))

-- $1 Double: 3225000
-- $2 Double: 5010000
-- $3 Double: 3230000
-- $4 Double: 5012500
