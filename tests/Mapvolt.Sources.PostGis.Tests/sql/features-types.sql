SELECT ST_AsBinary("geom"),
       0,
       "id"::text,
       "id"::text,
       "class"::text,
       "lanes"::text,
       "width"::text,
       "length"::text,
       "cost"::text,
       "tunnel"::text,
       "state"::text,
       CASE WHEN isfinite("built") AND "built" >= '0001-01-01' THEN "built"::text END,
       "opens"::text,
       CASE WHEN isfinite("counted") AND "counted" >= '0001-01-01' THEN replace("counted"::text, ' ', 'T') END,
       CASE WHEN isfinite("valid to") AND "valid to" >= '0001-01-01 00:00:00+00' THEN replace(("valid to" AT TIME ZONE 'UTC')::text, ' ', 'T') || 'Z' END,
       "rest"::text,
       translate(encode("photo", 'base64'), E'\n', ''),
       "more"::text,
       "code"::text,
       "a ""b"""::text
FROM "osm"."roads" AS t
WHERE true
ORDER BY t."id"
LIMIT $1 OFFSET $2

-- $1 Bigint: 1000
-- $2 Bigint: 2000
