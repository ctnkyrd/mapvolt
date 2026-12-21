SELECT "Post ""GIS""".ST_AsTWKB("geom"::"Post ""GIS""".geometry, $1, NULL::pg_catalog.int4, NULL::pg_catalog.int4, NULL::pg_catalog.bool, NULL::pg_catalog.bool),
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom"::"Post ""GIS""".geometry OPERATOR("Post ""GIS""".&&) "Post ""GIS""".ST_MakeEnvelope($2, $3, $4, $5, 0)

-- $1 Integer: 1
-- $2 Double: 3225000
-- $3 Double: 5010000
-- $4 Double: 3230000
-- $5 Double: 5012500
-- sort key: Integer
