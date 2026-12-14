SELECT ST_AsTWKB(ST_Force2D("geom"), $1),
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom" && ST_MakeEnvelope($2, $3, $4, $5)

-- $1 Integer: 1
-- $2 Double: 3225000
-- $3 Double: 5010000
-- $4 Double: 3230000
-- $5 Double: 5012500
-- sort key: Integer
