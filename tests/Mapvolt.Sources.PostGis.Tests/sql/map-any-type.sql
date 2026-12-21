SELECT "postgis".ST_AsTWKB(CASE WHEN "postgis".ST_GeometryType("geom"::"postgis".geometry) OPERATOR(pg_catalog.=) ANY ('{ST_Point,ST_LineString,ST_Polygon,ST_MultiPoint,ST_MultiLineString,ST_MultiPolygon}'::pg_catalog.text[])
                 THEN "geom"::"postgis".geometry
                 WHEN "postgis".ST_GeometryType("geom"::"postgis".geometry) OPERATOR(pg_catalog.=) ANY ('{ST_CircularString,ST_CompoundCurve,ST_CurvePolygon,ST_MultiCurve,ST_MultiSurface}'::pg_catalog.text[])
                 THEN "postgis".ST_CurveToLine("geom"::"postgis".geometry, $1, 1, 1)
                 WHEN "postgis".ST_GeometryType("geom"::"postgis".geometry) OPERATOR(pg_catalog.=) 'ST_GeometryCollection'
                  AND "postgis".ST_NPoints("postgis".ST_CurveToLine("geom"::"postgis".geometry, $1, 1, 1)) OPERATOR(pg_catalog.=) (("postgis".ST_NPoints("postgis".ST_CollectionExtract("postgis".ST_CurveToLine("geom"::"postgis".geometry, $1, 1, 1), 1)) OPERATOR(pg_catalog.+) "postgis".ST_NPoints("postgis".ST_CollectionExtract("postgis".ST_CurveToLine("geom"::"postgis".geometry, $1, 1, 1), 2))) OPERATOR(pg_catalog.+) "postgis".ST_NPoints("postgis".ST_CollectionExtract("postgis".ST_CurveToLine("geom"::"postgis".geometry, $1, 1, 1), 3)))
                 THEN "postgis".ST_Collect(ARRAY[
                   "postgis".ST_CollectionExtract("postgis".ST_CurveToLine("geom"::"postgis".geometry, $1, 1, 1), 1),
                   "postgis".ST_CollectionExtract("postgis".ST_CurveToLine("geom"::"postgis".geometry, $1, 1, 1), 2),
                   "postgis".ST_CollectionExtract("postgis".ST_CurveToLine("geom"::"postgis".geometry, $1, 1, 1), 3)]) END, $2, NULL::pg_catalog.int4, NULL::pg_catalog.int4, NULL::pg_catalog.bool, NULL::pg_catalog.bool),
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom"::"postgis".geometry OPERATOR("postgis".&&) "postgis".ST_MakeEnvelope($3, $4, $5, $6, 0)

-- $1 Double: 0.05
-- $2 Integer: 1
-- $3 Double: 3225000
-- $4 Double: 5010000
-- $5 Double: 3230000
-- $6 Double: 5012500
-- sort key: Integer
