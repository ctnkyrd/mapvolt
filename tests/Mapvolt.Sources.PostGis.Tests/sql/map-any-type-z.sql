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
       0,
       "id"
FROM "osm"."roads" AS t
WHERE "geom" && ST_MakeEnvelope($2, $3, $4, $5)

-- $1 Double: 0.05
-- $2 Double: 3225000
-- $3 Double: 5010000
-- $4 Double: 3230000
-- $5 Double: 5012500
-- sort key: Integer
