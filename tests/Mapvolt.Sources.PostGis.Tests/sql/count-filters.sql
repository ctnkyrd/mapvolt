SELECT count(*)::text
FROM "osm"."roads" AS t
WHERE ("tunnel" = $1)
  AND (("lanes" >= $2 AND "lanes" < $3))
  AND ("geom" && ST_MakeEnvelope($4, $5, $6, $7, 3857) AND "geom" @ ST_MakeEnvelope(-1e38, -1e38, 1e38, 1e38, 3857) AND ST_Intersects("geom", ST_Envelope(ST_MakeEnvelope($4, $5, $6, $7, 3857))))

-- $1 Boolean: False
-- $2 Bigint: 2
-- $3 Bigint: 5
-- $4 Double: 3225000
-- $5 Double: 5010000
-- $6 Double: 3230000
-- $7 Double: 5012500
