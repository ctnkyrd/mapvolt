SELECT "postgis".ST_AsBinary("geom"::"postgis".geometry),
       0,
       "id"::pg_catalog.text
FROM "osm"."roads" AS t
WHERE ("tunnel" OPERATOR(pg_catalog.=) $1)
  AND (("class"::pg_catalog.text OPERATOR(pg_catalog.~~*) $2 OR NOT ("lanes" IS NULL) OR ("geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($3, $4, $5, $6, 3857) AND "geom"::"postgis".geometry OPERATOR("postgis".@) "postgis".ST_MakeEnvelope('-1e38'::pg_catalog.float8, '-1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, '1e38'::pg_catalog.float8, 3857) AND "postgis".ST_Intersects("geom"::"postgis".geometry, "postgis".ST_Envelope("postgis".ST_MakeEnvelope($3, $4, $5, $6, 3857)))) OR ("lanes" OPERATOR(pg_catalog.=) ANY ($7) AND NOT (("class" OPERATOR(pg_catalog.=) $8 OR false)))))
ORDER BY t."id"
LIMIT $9 OFFSET $10

-- $1 Boolean: False
-- $2 Text: %way
-- $3 Double: 3225000
-- $4 Double: 5010000
-- $5 Double: 3230000
-- $6 Double: 5012500
-- $7 Bigint[]: 1, 2
-- $8 Text: path
-- $9 Bigint: 1000
-- $10 Bigint: 2000
