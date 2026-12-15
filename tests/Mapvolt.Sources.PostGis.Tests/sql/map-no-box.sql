SELECT ST_AsTWKB("geom", $1),
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom" IS NOT NULL

-- $1 Integer: 1
-- sort key: Integer
