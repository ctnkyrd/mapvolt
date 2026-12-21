SELECT "postgis".ST_AsBinary("geom"::"postgis".geometry),
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($1, $2, $3, $4, 0)

-- $1 Double: 3225000
-- $2 Double: 5010000
-- $3 Double: 3230000
-- $4 Double: 5012500
-- sort key: Integer
