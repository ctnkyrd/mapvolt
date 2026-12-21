SELECT "postgis".ST_AsBinary(CASE WHEN "postgis".ST_GeometryType("geom"::"postgis".geometry) OPERATOR(pg_catalog.=) ANY ('{ST_Point,ST_LineString,ST_Polygon,ST_MultiPoint,ST_MultiLineString,ST_MultiPolygon}'::pg_catalog.text[])
                 THEN "postgis".ST_Force2D("geom"::"postgis".geometry)
                 WHEN "postgis".ST_GeometryType("geom"::"postgis".geometry) OPERATOR(pg_catalog.=) ANY ('{ST_CircularString,ST_CompoundCurve,ST_CurvePolygon,ST_MultiCurve,ST_MultiSurface}'::pg_catalog.text[])
                 THEN "postgis".ST_CurveToLine("postgis".ST_Force2D("geom"::"postgis".geometry), $1, 1, 1)
                 WHEN "postgis".ST_GeometryType("geom"::"postgis".geometry) OPERATOR(pg_catalog.=) 'ST_GeometryCollection'
                  AND "postgis".ST_NPoints("postgis".ST_CurveToLine("postgis".ST_Force2D("geom"::"postgis".geometry), $1, 1, 1)) OPERATOR(pg_catalog.=) (("postgis".ST_NPoints("postgis".ST_CollectionExtract("postgis".ST_CurveToLine("postgis".ST_Force2D("geom"::"postgis".geometry), $1, 1, 1), 1)) OPERATOR(pg_catalog.+) "postgis".ST_NPoints("postgis".ST_CollectionExtract("postgis".ST_CurveToLine("postgis".ST_Force2D("geom"::"postgis".geometry), $1, 1, 1), 2))) OPERATOR(pg_catalog.+) "postgis".ST_NPoints("postgis".ST_CollectionExtract("postgis".ST_CurveToLine("postgis".ST_Force2D("geom"::"postgis".geometry), $1, 1, 1), 3)))
                 THEN "postgis".ST_Collect(ARRAY[
                   "postgis".ST_CollectionExtract("postgis".ST_CurveToLine("postgis".ST_Force2D("geom"::"postgis".geometry), $1, 1, 1), 1),
                   "postgis".ST_CollectionExtract("postgis".ST_CurveToLine("postgis".ST_Force2D("geom"::"postgis".geometry), $1, 1, 1), 2),
                   "postgis".ST_CollectionExtract("postgis".ST_CurveToLine("postgis".ST_Force2D("geom"::"postgis".geometry), $1, 1, 1), 3)]) END),
       CASE WHEN "geom" IS NULL THEN 0 ELSE 1 END,
       "id"::pg_catalog.text,
       "class"::pg_catalog.text
FROM "osm"."roads" AS t
WHERE true
ORDER BY t."id"
LIMIT $2 OFFSET $3

-- $1 Double: 0.001
-- $2 Bigint: 1000
-- $3 Bigint: 2000
