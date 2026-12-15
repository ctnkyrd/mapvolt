SELECT count(*)::text
FROM "osm"."roads" AS t
WHERE (("class"::text LIKE $1 AND "state"::text ILIKE $2 AND "code"::text LIKE $3))

-- $1 Text: a\_b%'; DROP TABLE roads; --
-- $2 Text: op_n
-- $3 Text: a0ee%
