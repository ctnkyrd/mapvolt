SELECT ST_AsBinary("geom"),
       0,
       "id"::text,
       ("valid to" AT TIME ZONE 'UTC')::text,
       CASE WHEN isfinite("valid to") AND "valid to" >= '0001-01-01 00:00:00+00' THEN replace(("valid to" AT TIME ZONE 'UTC')::text, ' ', 'T') || 'Z' END
FROM "osm"."roads" AS t
WHERE true
ORDER BY t."id", t."valid to"
LIMIT $1 OFFSET $2

-- $1 Bigint: 1000
-- $2 Bigint: 2000
