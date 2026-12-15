SELECT count(*)::text
FROM "osm"."roads" AS t
WHERE (("class" = $1 OR "lanes" IS NULL))

-- $1 Text: motorway
