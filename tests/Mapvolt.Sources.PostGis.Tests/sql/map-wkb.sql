SELECT ST_AsBinary("geom"),
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom" && ST_MakeEnvelope($1, $2, $3, $4)

-- $1 Double: 3225000
-- $2 Double: 5010000
-- $3 Double: 3230000
-- $4 Double: 5012500
-- sort key: Integer
