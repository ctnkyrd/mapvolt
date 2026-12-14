SELECT ST_AsBinary(CASE WHEN ST_GeometryType("geom") IN ('ST_Point', 'ST_LineString', 'ST_Polygon', 'ST_MultiPoint', 'ST_MultiLineString', 'ST_MultiPolygon')
                 THEN ST_Force2D("geom")
                 WHEN ST_GeometryType("geom") IN ('ST_CircularString', 'ST_CompoundCurve', 'ST_CurvePolygon', 'ST_MultiCurve', 'ST_MultiSurface')
                 THEN ST_CurveToLine(ST_Force2D("geom"), $1, 1, 1)
                 WHEN ST_GeometryType("geom") = 'ST_GeometryCollection'
                  AND ST_NPoints(ST_CurveToLine(ST_Force2D("geom"), $1, 1, 1)) = ST_NPoints(ST_CollectionExtract(ST_CurveToLine(ST_Force2D("geom"), $1, 1, 1), 1)) + ST_NPoints(ST_CollectionExtract(ST_CurveToLine(ST_Force2D("geom"), $1, 1, 1), 2)) + ST_NPoints(ST_CollectionExtract(ST_CurveToLine(ST_Force2D("geom"), $1, 1, 1), 3))
                 THEN ST_Collect(ARRAY[
                   ST_CollectionExtract(ST_CurveToLine(ST_Force2D("geom"), $1, 1, 1), 1),
                   ST_CollectionExtract(ST_CurveToLine(ST_Force2D("geom"), $1, 1, 1), 2),
                   ST_CollectionExtract(ST_CurveToLine(ST_Force2D("geom"), $1, 1, 1), 3)]) END),
       CASE WHEN "geom" IS NULL THEN 0 ELSE 1 END,
       "id"::text,
       "class"::text
FROM "osm"."roads" AS t
WHERE true
ORDER BY t."id"
LIMIT $2 OFFSET $3

-- $1 Double: 0.001
-- $2 Bigint: 1000
-- $3 Bigint: 2000
