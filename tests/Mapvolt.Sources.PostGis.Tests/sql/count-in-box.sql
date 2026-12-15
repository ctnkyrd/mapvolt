SELECT count(*)::text
FROM "osm"."roads" AS t
WHERE (("geom" && ST_MakeEnvelope($1, $2, $3, $4, 3857) AND "geom" @ ST_MakeEnvelope(-1e38, -1e38, 1e38, 1e38, 3857) AND ST_Intersects("geom", ST_Envelope(ST_MakeEnvelope($1, $2, $3, $4, 3857)))))

-- $1 Double: 3225000
-- $2 Double: 5010000
-- $3 Double: 3230000
-- $4 Double: 5012500
