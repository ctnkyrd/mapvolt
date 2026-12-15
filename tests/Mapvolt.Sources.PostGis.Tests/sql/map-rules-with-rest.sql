SELECT ST_AsTWKB("geom", $1),
       CASE WHEN "class" = $2 THEN 0 WHEN "class" = ANY ($3) THEN 1 ELSE 3 END,
       "id"
FROM "osm"."roads" AS t
WHERE "geom" && ST_MakeEnvelope($4, $5, $6, $7)
  AND "tunnel" = $8

-- $1 Integer: 1
-- $2 Text: motorway
-- $3 Text[]: primary, secondary
-- $4 Double: 3225000
-- $5 Double: 5010000
-- $6 Double: 3230000
-- $7 Double: 5012500
-- $8 Boolean: False
-- sort key: Integer
