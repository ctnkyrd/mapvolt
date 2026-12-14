-- Makes the demo tables from an OpenStreetMap extract. Only needed to make istanbul.sql.gz again, see README.md.
-- Input: the tables points, lines and multipolygons that ogr2ogr writes from an .osm.pbf file.
DROP SCHEMA IF EXISTS osm CASCADE;
CREATE SCHEMA osm;

-- Rings that the cut left with fewer than four points are no polygons.
DELETE FROM multipolygons WHERE ST_NPoints(geom) < 4;

CREATE TEMP TABLE area AS
SELECT ST_Transform(ST_MakeEnvelope(28.945, 41.000, 29.020, 41.040, 4326), 3857) AS geom;

-- OpenStreetMap has no polygon for the sea, only the coastline, with land on its left side. Cut the area along the
-- coastline. A piece is sea if a point just right of the coastline lies in it.
CREATE TEMP TABLE coast AS
SELECT (ST_Dump(ST_Intersection(ST_Transform(l.geom, 3857), a.geom))).geom
FROM lines l, area a
WHERE l.other_tags LIKE '%"natural"=>"coastline"%' AND ST_Intersects(ST_Transform(l.geom, 3857), a.geom);

CREATE TABLE osm.sea AS
WITH edges AS (
    SELECT ST_Node(ST_Collect(geom)) AS geom
    FROM (SELECT geom FROM coast UNION ALL SELECT ST_Boundary(geom) FROM area) e
),
pieces AS (SELECT (ST_Dump(ST_Polygonize(geom))).geom FROM edges),
sides AS (
    SELECT s.geom AS line, ST_LineInterpolatePoint(s.geom, 0.5) AS middle,
           ST_Azimuth(ST_StartPoint(s.geom), ST_EndPoint(s.geom)) + pi() / 2 AS direction
    FROM (SELECT (ST_DumpSegments(geom)).geom FROM coast) s
    WHERE ST_Length(s.geom) > 1
)
SELECT row_number() OVER ()::int AS id, ST_ReducePrecision(p.geom, 0.1)::geometry(Polygon, 3857) AS geom
FROM pieces p
WHERE (
    SELECT count(*) FILTER (WHERE ST_Contains(p.geom, ST_Project(middle, 0.3, direction))) >
           count(*) FILTER (WHERE ST_Contains(p.geom, ST_Project(middle, -0.3, direction)))
    FROM sides WHERE ST_DWithin(p.geom, line, 1)
);

CREATE TABLE osm.green AS
SELECT row_number() OVER (ORDER BY ST_Area(m.geom) DESC)::int AS id, m.name,
       CASE WHEN landuse = 'cemetery' OR amenity = 'grave_yard' THEN 'cemetery'
            WHEN "natural" = 'wood' OR landuse = 'forest' THEN 'wood' ELSE 'park' END AS class,
       ST_Multi(ST_CollectionExtract(ST_ReducePrecision(ST_Intersection(ST_MakeValid(ST_Transform(m.geom, 3857)), a.geom), 0.1), 3))
           ::geometry(MultiPolygon, 3857) AS geom
FROM multipolygons m, area a
WHERE ST_Intersects(ST_Transform(m.geom, 3857), a.geom) AND building IS NULL
  AND (leisure IN ('park', 'garden') OR landuse IN ('cemetery', 'forest', 'grass') OR "natural" = 'wood' OR amenity = 'grave_yard');

CREATE TABLE osm.buildings AS
SELECT row_number() OVER (ORDER BY ST_GeoHash(ST_Centroid(ST_Envelope(m.geom))))::int AS id, m.name,
       CASE WHEN building = 'mosque' OR (amenity = 'place_of_worship') THEN 'worship'
            WHEN historic IS NOT NULL OR tourism IN ('museum', 'attraction') THEN 'landmark' ELSE 'other' END AS class,
       ST_Multi(ST_CollectionExtract(ST_ReducePrecision(ST_MakeValid(ST_Transform(m.geom, 3857)), 0.1), 3))
           ::geometry(MultiPolygon, 3857) AS geom
FROM multipolygons m, area a
WHERE building IS NOT NULL AND ST_Contains(a.geom, ST_Transform(m.geom, 3857));

CREATE TABLE osm.roads AS
SELECT row_number() OVER ()::int AS id, l.name,
       CASE WHEN highway IN ('motorway', 'motorway_link', 'trunk', 'trunk_link') THEN 'motorway'
            WHEN highway IN ('primary', 'primary_link', 'secondary', 'secondary_link') THEN 'primary'
            WHEN highway IN ('tertiary', 'tertiary_link') THEN 'tertiary'
            WHEN highway IN ('footway', 'path', 'steps', 'pedestrian', 'cycleway') THEN 'foot' ELSE 'street' END AS class,
       coalesce(other_tags LIKE '%"tunnel"=>"yes"%', false) AS tunnel,
       ST_Multi(ST_CollectionExtract(ST_SnapToGrid(ST_Intersection(ST_Transform(l.geom, 3857), a.geom), 0.1), 2))
           ::geometry(MultiLineString, 3857) AS geom
FROM lines l, area a
WHERE highway IS NOT NULL AND highway NOT IN ('proposed', 'construction', 'platform', 'corridor', 'elevator', 'razed', 'abandoned')
  AND ST_Intersects(ST_Transform(l.geom, 3857), a.geom);

CREATE TABLE osm.rails AS
SELECT row_number() OVER ()::int AS id, l.name,
       railway AS class,
       coalesce(other_tags LIKE '%"tunnel"=>"yes"%', false) AS tunnel,
       ST_Multi(ST_CollectionExtract(ST_SnapToGrid(ST_Intersection(ST_Transform(l.geom, 3857), a.geom), 0.1), 2))
           ::geometry(MultiLineString, 3857) AS geom
FROM lines l, area a
WHERE railway IN ('tram', 'rail', 'light_rail', 'subway', 'funicular')
  AND ST_Intersects(ST_Transform(l.geom, 3857), a.geom);

CREATE TABLE osm.stops AS
SELECT row_number() OVER ()::int AS id, p.name,
       CASE WHEN other_tags LIKE '%"amenity"=>"ferry_terminal"%' THEN 'ferry'
            WHEN other_tags LIKE '%"railway"=>"station"%' THEN 'station' ELSE 'tram' END AS class,
       ST_SnapToGrid(ST_Transform(p.geom, 3857), 0.1)::geometry(Point, 3857) AS geom
FROM points p, area a
WHERE ST_Intersects(ST_Transform(p.geom, 3857), a.geom)
  AND (other_tags LIKE '%"amenity"=>"ferry_terminal"%' OR other_tags LIKE '%"railway"=>"station"%'
       OR other_tags LIKE '%"railway"=>"tram_stop"%');

DELETE FROM osm.sea WHERE ST_IsEmpty(geom);
DELETE FROM osm.green WHERE geom IS NULL OR ST_IsEmpty(geom);
-- Names of flats and shops are not needed here, and some are names of people.
UPDATE osm.buildings SET name = NULL WHERE class = 'other';
DELETE FROM osm.buildings WHERE geom IS NULL OR ST_IsEmpty(geom);
DELETE FROM osm.roads WHERE geom IS NULL OR ST_IsEmpty(geom);
DELETE FROM osm.rails WHERE geom IS NULL OR ST_IsEmpty(geom);
