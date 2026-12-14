SELECT coalesce(array_agg(DISTINCT srid), ARRAY[]::int4[])
FROM (SELECT ST_SRID("geom") AS srid FROM "osm"."roads" WHERE "geom" IS NOT NULL LIMIT 1000) s
