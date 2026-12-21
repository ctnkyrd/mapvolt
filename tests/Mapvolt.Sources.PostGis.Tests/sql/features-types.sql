SELECT "postgis".ST_AsBinary("geom"::"postgis".geometry),
       0,
       "id"::pg_catalog.text,
       "id"::pg_catalog.text,
       "class"::pg_catalog.text,
       "lanes"::pg_catalog.text,
       "width"::pg_catalog.text,
       "length"::pg_catalog.text,
       "cost"::pg_catalog.text,
       "tunnel"::pg_catalog.text,
       CASE WHEN "state" IS NULL THEN NULL ELSE pg_catalog.format('%s', "state") END,
       CASE WHEN pg_catalog.isfinite("built") AND "built" OPERATOR(pg_catalog.>=) '0001-01-01' THEN "built"::pg_catalog.text END,
       "opens"::pg_catalog.text,
       CASE WHEN pg_catalog.isfinite("counted") AND "counted" OPERATOR(pg_catalog.>=) '0001-01-01' THEN pg_catalog.replace("counted"::pg_catalog.text, ' ', 'T') END,
       CASE WHEN pg_catalog.isfinite("valid to") AND "valid to" OPERATOR(pg_catalog.>=) '0001-01-01 00:00:00+00' THEN pg_catalog.replace(("valid to" AT TIME ZONE 'UTC')::pg_catalog.text, ' ', 'T') OPERATOR(pg_catalog.||) 'Z' END,
       "rest"::pg_catalog.text,
       pg_catalog.translate(pg_catalog.encode("photo", 'base64'), E'\n', ''),
       "more"::pg_catalog.text,
       "code"::pg_catalog.text,
       "a ""b"""::pg_catalog.text
FROM "osm"."roads" AS t
WHERE true
ORDER BY t."id"
LIMIT $1 OFFSET $2

-- $1 Bigint: 1000
-- $2 Bigint: 2000
