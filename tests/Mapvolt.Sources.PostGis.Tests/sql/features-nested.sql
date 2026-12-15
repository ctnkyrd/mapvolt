SELECT ST_AsBinary("geom"),
       0,
       "id"::text
FROM "osm"."roads" AS t
WHERE ("tunnel" = $1)
  AND (("class"::text ILIKE $2 OR NOT ("lanes" IS NULL) OR ("geom" && ST_MakeEnvelope($3, $4, $5, $6, 3857) AND "geom" @ ST_MakeEnvelope(-1e38, -1e38, 1e38, 1e38, 3857) AND ST_Intersects("geom", ST_Envelope(ST_MakeEnvelope($3, $4, $5, $6, 3857)))) OR ("lanes" = ANY ($7) AND NOT (("class" = $8 OR false)))))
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
