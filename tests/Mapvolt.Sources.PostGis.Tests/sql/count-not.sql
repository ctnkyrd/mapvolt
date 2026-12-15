SELECT count(*)::text
FROM "osm"."roads" AS t
WHERE (NOT ("lanes" = $1))

-- $1 Bigint: 2
