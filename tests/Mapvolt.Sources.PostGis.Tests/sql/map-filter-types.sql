SELECT ST_AsTWKB("geom", $1),
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom" && ST_MakeEnvelope($2, $3, $4, $5)
  AND (("lanes" >= $6 AND "lanes" < $7 AND "width" <> $8) AND "built" <= $9 AND "state"::text = $10 AND "a ""b""" > $11 AND "lanes" = ANY ($12))

-- $1 Integer: 1
-- $2 Double: 3225000
-- $3 Double: 5010000
-- $4 Double: 3230000
-- $5 Double: 5012500
-- $6 Bigint: 2
-- $7 Bigint: 5
-- $8 Real: 0.1
-- $9 Date: 2026-12-31
-- $10 Text: open
-- $11 Text: '; DROP TABLE roads; --
-- $12 Bigint[]: 1, 2
-- sort key: Integer
