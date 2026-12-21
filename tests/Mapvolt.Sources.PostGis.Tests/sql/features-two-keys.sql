SELECT "postgis".ST_AsBinary("geom"::"postgis".geometry),
       0,
       "id"::pg_catalog.text,
       ("valid to" AT TIME ZONE 'UTC')::pg_catalog.text,
       CASE WHEN pg_catalog.isfinite("valid to") AND "valid to" OPERATOR(pg_catalog.>=) '0001-01-01 00:00:00+00' THEN pg_catalog.replace(("valid to" AT TIME ZONE 'UTC')::pg_catalog.text, ' ', 'T') OPERATOR(pg_catalog.||) 'Z' END
FROM "osm"."roads" AS t
WHERE true
ORDER BY t."id", t."valid to"
LIMIT $1 OFFSET $2

-- $1 Bigint: 1000
-- $2 Bigint: 2000
