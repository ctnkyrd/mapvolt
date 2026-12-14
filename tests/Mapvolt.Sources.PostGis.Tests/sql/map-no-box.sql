SELECT ST_AsTWKB("geom", $1),
       0,
       "id"
FROM "osm"."roads"
WHERE "geom" IS NOT NULL

-- $1 Integer: 1
-- sort key: Integer
