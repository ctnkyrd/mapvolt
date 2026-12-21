SELECT COALESCE(pg_catalog.array_agg(DISTINCT srid), ARRAY[]::pg_catalog.int4[])
FROM (SELECT "postgis".ST_SRID("geom"::"postgis".geometry) AS srid FROM "osm"."roads" WHERE "geom" IS NOT NULL LIMIT 1000) s
