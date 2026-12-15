SELECT ST_AsBinary("geom"),
       0,
       "id"::text
FROM "osm"."roads" AS t
WHERE (NOT (("geom" && ST_MakeEnvelope($1, $2, $3, $4, 0) AND "geom" @ ST_MakeEnvelope(-1e38, -1e38, 1e38, 1e38, 0) AND ST_Intersects(ST_SetSRID("geom", 0), ST_Envelope(ST_MakeEnvelope($1, $2, $3, $4, 0))))))
  AND ("geom" && ST_MakeEnvelope($5, $6, $7, $8, 0) AND "geom" @ ST_MakeEnvelope(-1e38, -1e38, 1e38, 1e38, 0) AND ST_Intersects(ST_SetSRID("geom", 0), ST_Envelope(ST_MakeEnvelope($5, $6, $7, $8, 0))))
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
