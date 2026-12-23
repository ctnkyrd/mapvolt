-- Test data of the acceptance tests. Written by hand, no foreign data.
--
-- Can be run again and again: it drops what it creates. It refuses a database whose name does
-- not contain "test", because it also creates the tables of the example in the specification
-- (cadastre.parcels, osm.roads, transit.stops).
--
-- How to read the coordinates. Most maps of the tests show the same box in EPSG:3857 on
-- 256 x 256 pixels:
--     west 3600000, south 4800000, east 3600256, north 4800256
-- so one pixel is one unit. mapvolt_acceptance.at() takes a shape in picture coordinates,
-- x from the left edge and y from the top edge, both in pixels, and gives the shape on the map:
--     X = 3600000 + x        Y = 4800256 - y
-- A rectangle from (40 16) to (80 56) therefore covers the pixel columns 40 to 79 and the pixel
-- rows 16 to 55 completely and no other pixel at all. Coordinates may lie outside the picture.

do $$
begin
    if current_database() not like '%test%' then
        raise exception 'seed.sql refuses the database "%": its name does not contain "test"', current_database();
    end if;
end
$$;

set client_min_messages = warning;
create extension if not exists postgis;

drop schema if exists mapvolt_acceptance cascade;
create schema mapvolt_acceptance;

create function mapvolt_acceptance.at(wkt text) returns geometry
language sql immutable strict as
$$ select public.ST_Affine(public.ST_GeomFromText(wkt, 3857), 1, 0, 0, -1, 3600000, 4800256) $$;

-- A rectangle in picture coordinates: left, top, right, bottom.
create function mapvolt_acceptance.rect(l float8, t float8, r float8, b float8) returns geometry
language sql immutable strict as
$$ select public.ST_MakeEnvelope(3600000 + l, 4800256 - b, 3600000 + r, 4800256 - t, 3857) $$;

-- North, south, east and west in plain map coordinates, without the helpers above.
-- 1: north-west, columns 40 to 79, rows 16 to 55. 2: south-east, columns 160 to 219, rows 196 to 225.
create table mapvolt_acceptance.compass (id int primary key, geom geometry(Polygon, 3857));
insert into mapvolt_acceptance.compass values
    (1, 'SRID=3857;POLYGON((3600040 4800200, 3600080 4800200, 3600080 4800240, 3600040 4800240, 3600040 4800200))'),
    (2, 'SRID=3857;POLYGON((3600160 4800030, 3600220 4800030, 3600220 4800060, 3600160 4800060, 3600160 4800030))');

-- The same two rectangles in degrees. Computed outside PostGIS with the closed formula of the sphere:
-- lon = X / 6378137, lat = atan(sinh(Y / 6378137)).
create table mapvolt_acceptance.compass_degrees (id int primary key, geom geometry(Polygon, 4326));
insert into mapvolt_acceptance.compass_degrees values
    (1, 'SRID=4326;POLYGON((
        32.339709554416 39.546097597702,
        32.340068880530 39.546097597702,
        32.340068880530 39.546374678034,
        32.339709554416 39.546374678034,
        32.339709554416 39.546097597702))'),
    (2, 'SRID=4326;POLYGON((
        32.340787532757 39.544919993952,
        32.341326521928 39.544919993952,
        32.341326521928 39.545127807831,
        32.340787532757 39.545127807831,
        32.340787532757 39.544919993952))');

-- Rectangles many degrees wide, for maps in degrees. The third one lies beyond the end of EPSG:3857 at 85.05 degrees.
create table mapvolt_acceptance.wide_degrees (id int primary key, geom geometry(Polygon, 4326));
insert into mapvolt_acceptance.wide_degrees values
    (1, ST_MakeEnvelope(24, 40, 28, 44, 4326)),
    (2, ST_MakeEnvelope(40, 32, 48, 34, 4326)),
    (3, ST_MakeEnvelope(100, 86, 110, 89, 4326));
create table mapvolt_acceptance.wide_metres (id int primary key, geom geometry(Polygon, 3857));
insert into mapvolt_acceptance.wide_metres
select id, ST_Transform(geom, 3857) from mapvolt_acceptance.wide_degrees where id < 3;

-- Squares of 16 pixels on a grid of 32: square n has its left edge at 8 + 32 * (n % 8) and its
-- top edge at 8 + 32 * (n / 8).
create table mapvolt_acceptance.swatches (
    id int primary key, label text, amount int, ratio float8, flag boolean, geom geometry(Polygon, 3857));
insert into mapvolt_acceptance.swatches
select v.id, v.label, v.amount, v.ratio, v.flag,
       mapvolt_acceptance.rect(8 + 32 * (v.id % 8), 8 + 32 * (v.id / 8), 24 + 32 * (v.id % 8), 24 + 32 * (v.id / 8))
from (values
    (0, 'red',                          5,    0.5,  true),
    (1, 'green',                        10,   1.5,  false),
    (2, 'lime',                         15,   2.5,  true),
    (3, null,                           20,   null, null),
    (4, 'blue',                         null, 2.5,  false),
    (5, 'İstanbul ığüşöç',              25,   -1.0, true),
    (6, 'O''Brien"; drop table x; --',  30,   1e3,  false),
    (7, 'Red',                          10,   0.5,  null),
    (8, '',                             -5,   0.0,  true)
) as v (id, label, amount, ratio, flag);

-- Overlapping squares. The row order and the key order both contradict the rule order of the tests.
create table mapvolt_acceptance.stack (id int primary key, class text, geom geometry(Polygon, 3857));
insert into mapvolt_acceptance.stack values
    (3, 'other',  mapvolt_acceptance.rect(100, 20, 200, 120)),
    (2, 'bottom', mapvolt_acceptance.rect(80, 80, 180, 180)),
    (1, 'top',    mapvolt_acceptance.rect(40, 40, 140, 140));

-- Lines that leave the picture on both sides, so no line end is visible.
create table mapvolt_acceptance.crossing (id int primary key, class text, geom geometry(LineString, 3857));
insert into mapvolt_acceptance.crossing values
    (1, 'major', mapvolt_acceptance.at('LINESTRING(128 -100, 128 356)')),
    (2, 'minor', mapvolt_acceptance.at('LINESTRING(-100 100, 356 100)')),
    (3, 'major', mapvolt_acceptance.at('LINESTRING(-100 180, 356 180)'));

-- Points. "outside" lies 4 pixels left of the picture: a large symbol still reaches into it.
-- The line below the picture does the same at its lower edge (row 256 is the first one outside).
create table mapvolt_acceptance.places (id int primary key, kind text, geom geometry(Point, 3857));
insert into mapvolt_acceptance.places values
    (1, 'inside',  mapvolt_acceptance.at('POINT(64 64)')),
    (2, 'outside', mapvolt_acceptance.at('POINT(-4 128)'));
create table mapvolt_acceptance.border_line (id int primary key, geom geometry(LineString, 3857));
insert into mapvolt_acceptance.border_line values (1, mapvolt_acceptance.at('LINESTRING(-100 258, 356 258)'));

create table mapvolt_acceptance.nothing_here (id int primary key, geom geometry(Polygon, 3857));

-- Names that need quotes and are not ASCII.
create table mapvolt_acceptance."İlçe Sınırı" ("Kimlik" int primary key, "Adı" text, "Şekil" geometry(Polygon, 3857));
insert into mapvolt_acceptance."İlçe Sınırı" values
    (1, 'Çankaya', mapvolt_acceptance.rect(40, 40, 80, 80)),
    (2, 'Iğdır',   mapvolt_acceptance.rect(120, 40, 160, 80));

-- The cases of section 4 of the specification in one column that allows every type. The tests choose
-- one group at a time. "witness" rows are ordinary rectangles that must be drawn next to the odd row.
create table mapvolt_acceptance.geometry_cases (
    id int generated always as identity primary key, grp text not null, geom geometry(Geometry, 3857));
insert into mapvolt_acceptance.geometry_cases (grp, geom) values
    ('nothing', null),
    ('nothing', mapvolt_acceptance.at('POLYGON EMPTY')),
    ('nothing', mapvolt_acceptance.at('POINT EMPTY')),
    ('nothing', mapvolt_acceptance.at('MULTILINESTRING EMPTY')),
    ('nothing', mapvolt_acceptance.at('GEOMETRYCOLLECTION EMPTY')),
    ('nothing', mapvolt_acceptance.rect(40, 40, 80, 80)),
    ('multipolygon', mapvolt_acceptance.at(
        'MULTIPOLYGON(((20 20, 60 20, 60 60, 20 60, 20 20)), ((100 120, 180 120, 180 200, 100 200, 100 120)))')),
    ('multiline', mapvolt_acceptance.at('MULTILINESTRING((-100 40, 356 40), (-100 200, 356 200))')),
    ('multipoint', mapvolt_acceptance.at('MULTIPOINT((64 64), (192 192))')),
    ('collection', mapvolt_acceptance.at(
        'GEOMETRYCOLLECTION(POLYGON((20 20, 60 20, 60 60, 20 60, 20 20)), LINESTRING(-100 128, 356 128), POINT(192 192))')),
    -- A square of 80 with a hole of 40, for every pair of ring directions.
    ('holes', mapvolt_acceptance.at(
        'POLYGON((20 20, 100 20, 100 100, 20 100, 20 20), (40 40, 80 40, 80 80, 40 80, 40 40))')),
    ('holes', mapvolt_acceptance.at(
        'POLYGON((140 20, 220 20, 220 100, 140 100, 140 20), (160 40, 160 80, 200 80, 200 40, 160 40))')),
    ('holes', mapvolt_acceptance.at(
        'POLYGON((20 140, 20 220, 100 220, 100 140, 20 140), (40 160, 80 160, 80 200, 40 200, 40 160))')),
    ('holes', mapvolt_acceptance.at(
        'POLYGON((140 140, 140 220, 220 220, 220 140, 140 140), (160 160, 160 200, 200 200, 200 160, 160 160))')),
    -- One ring that goes round the same square twice: filled by the non-zero rule, empty by the even-odd rule.
    ('twice', mapvolt_acceptance.at(
        'POLYGON((40 40, 100 40, 100 100, 40 100, 40 40, 100 40, 100 100, 40 100, 40 40))')),
    -- A circle with radius 40 round (128 128), and an arc with radius 100 round the same point.
    ('curve', mapvolt_acceptance.at('CURVEPOLYGON(CIRCULARSTRING(88 128, 128 88, 168 128, 128 168, 88 128))')),
    ('multisurface', mapvolt_acceptance.at(
        'MULTISURFACE(CURVEPOLYGON(CIRCULARSTRING(88 128, 128 88, 168 128, 128 168, 88 128)))')),
    ('arc', mapvolt_acceptance.at('CIRCULARSTRING(28 128, 128 28, 228 128)')),
    -- Covers the whole picture, but has coordinates above 1e9, so the row is skipped.
    ('far', mapvolt_acceptance.at('POLYGON((-2e9 -2e9, 2e9 -2e9, 2e9 2e9, -2e9 2e9, -2e9 -2e9))')),
    ('far', mapvolt_acceptance.rect(40, 40, 80, 80)),
    ('not finite', ST_SetSRID(ST_MakeLine(ST_MakePoint('NaN', 'NaN'), ST_MakePoint('NaN', 'NaN')), 3857)),
    ('not finite', ST_SetSRID(ST_MakeLine(ST_MakePoint('-Infinity', 4800128), ST_MakePoint('Infinity', 4800128)), 3857)),
    ('not finite', mapvolt_acceptance.rect(40, 40, 80, 80)),
    ('surfaces', mapvolt_acceptance.at('TRIANGLE((120 20, 200 20, 200 100, 120 20))')),
    ('surfaces', mapvolt_acceptance.at('TIN(((120 120, 200 120, 200 200, 120 120)))')),
    ('surfaces', mapvolt_acceptance.at('POLYHEDRALSURFACE(((20 120, 60 120, 60 160, 20 160, 20 120)))')),
    ('surfaces', mapvolt_acceptance.rect(40, 40, 80, 80));

-- The same for columns with a declared type.
create table mapvolt_acceptance.curves (id int primary key, geom geometry(CurvePolygon, 3857));
insert into mapvolt_acceptance.curves values
    (1, mapvolt_acceptance.at('CURVEPOLYGON(CIRCULARSTRING(88 128, 128 88, 168 128, 128 168, 88 128))'));
-- Three geometry columns, so a layer must name the one it wants.
create table mapvolt_acceptance.dimensions (
    id int primary key, z geometry(PolygonZ, 3857), m geometry(PolygonM, 3857), zm geometry(PolygonZM, 3857));
insert into mapvolt_acceptance.dimensions values (1,
    mapvolt_acceptance.at('POLYGON Z((20 20 7, 60 20 7, 60 60 7, 20 60 7, 20 20 7))'),
    mapvolt_acceptance.at('POLYGON M((100 20 8, 140 20 8, 140 60 8, 100 60 8, 100 20 8))'),
    mapvolt_acceptance.at('POLYGON ZM((180 20 7 8, 220 20 7 8, 220 60 7 8, 180 60 7 8, 180 20 7 8))'));

-- No SRID, with the coordinates of the first compass square, and a system that this server does not offer: the axes
-- of EPSG:2046 run south and west.
create table mapvolt_acceptance.without_srid (id int primary key, geom geometry(Polygon));
insert into mapvolt_acceptance.without_srid
select id, ST_SetSRID(geom, 0) from mapvolt_acceptance.compass where id = 1;
create table mapvolt_acceptance.other_srid (id int primary key, geom geometry(Polygon, 2046));
insert into mapvolt_acceptance.other_srid values
    (1, ST_MakeEnvelope(10000, 3700000, 11000, 3701000, 2046));

-- The same 48 overlapping squares in two physical orders. The outline shows which one lies on top.
create table mapvolt_acceptance.order_forward (
    id int primary key, code text not null unique, class text, geom geometry(Polygon, 3857));
create table mapvolt_acceptance.order_backward (like mapvolt_acceptance.order_forward including all);
insert into mapvolt_acceptance.order_forward
select i, 'K-' || md5(i::text), case when i % 3 = 0 then 'a' else 'b' end,
       mapvolt_acceptance.rect(10 + (i * 37) % 170, 10 + (i * 53) % 170, 60 + (i * 37) % 170, 60 + (i * 53) % 170)
from generate_series(1, 48) i order by i;
insert into mapvolt_acceptance.order_backward select * from mapvolt_acceptance.order_forward order by id desc;
create view mapvolt_acceptance.order_forward_view as select class, geom from mapvolt_acceptance.order_forward;
create view mapvolt_acceptance.order_backward_view as select class, geom from mapvolt_acceptance.order_backward;

-- Exactly 1,000 points inside the picture, for the limit on rows.
create view mapvolt_acceptance.crowd as
select i as id, ST_SetSRID(ST_MakePoint(3600010 + 5 * (i % 40), 4800010 + 5 * (i / 40)), 3857)::geometry(Point, 3857) as geom
from generate_series(0, 999) i;

-- 16,000 lines with 120 corners that all matter at one unit per pixel, for the limit on memory.
-- By section 8 a waiting row needs 69 + 8 * 120 = 1,029 bytes, so all of them need 16.5 MB.
create table mapvolt_acceptance.zigzag (id int primary key, geom geometry(LineString, 3857));
insert into mapvolt_acceptance.zigzag
select 1, ST_MakeLine(mapvolt_acceptance.at(format('POINT(%s %s)', 8 + 2 * i, case when i % 2 = 0 then 20 else 230 end)) order by i)
from generate_series(0, 119) i;
create view mapvolt_acceptance.zigzags as
select i as id, z.geom from generate_series(1, 16000) i cross join mapvolt_acceptance.zigzag z;

-- The tests lock this table to make a query wait for as long as they need.
create table mapvolt_acceptance.gate (id int primary key, geom geometry(Polygon, 3857));
insert into mapvolt_acceptance.gate values (1, mapvolt_acceptance.rect(40, 40, 80, 80));

-- 50,000 points, 100 units apart, with a spatial index. Point (m, n) lies at 3600050 + 100 m, 4800050 + 100 n.
create table mapvolt_acceptance.many_points (id int primary key, geom geometry(Point, 3857));
insert into mapvolt_acceptance.many_points
select 500 * n + m, ST_SetSRID(ST_MakePoint(3600050 + 100 * m, 4800050 + 100 * n), 3857)
from generate_series(0, 99) n, generate_series(0, 499) m;
create index many_points_geom_idx on mapvolt_acceptance.many_points using gist (geom);

-- The tables of the example in section 1.1 of the specification, filled with shapes that cross the
-- tile edges of the box 3600000 4800000 3601024 4801024 at all angles.
create schema if not exists cadastre;
create schema if not exists osm;
create schema if not exists transit;

drop table if exists cadastre.parcels cascade;
create table cadastre.parcels (id int primary key, status text, geom geometry(Polygon, 3857));
with corner as (
    select i, j, ST_MakePoint(3600000 + 43 * i + 9 * sin(i * 1.7 + j * 2.3), 4800000 + 43 * j + 9 * cos(i * 2.9 + j * 1.3)) as p
    from generate_series(-1, 25) i, generate_series(-1, 25) j
)
insert into cadastre.parcels
select 100 * (a.j + 2) + a.i + 2,
       case (a.i * 7 + a.j * 3 + 100) % 11 when 0 then 'disputed' when 1 then null else 'clear' end,
       ST_SetSRID(ST_MakePolygon(ST_MakeLine(array[a.p, b.p, c.p, d.p, a.p])), 3857)
from corner a
join corner b on b.i = a.i + 1 and b.j = a.j
join corner c on c.i = a.i + 1 and c.j = a.j + 1
join corner d on d.i = a.i and d.j = a.j + 1;
create index on cadastre.parcels using gist (geom);

drop table if exists osm.roads cascade;
create table osm.roads (id int primary key, class text, tunnel boolean, geom geometry(LineString, 3857));
insert into osm.roads
select r, (array['motorway', 'primary', 'secondary', 'footway', 'residential'])[1 + r % 5], r % 9 = 0,
       ST_SetSRID(ST_MakeLine(
           ST_MakePoint(
               3600512 + (k * 90 - 540) * cos(r * 0.37) - (r * 61 % 900 - 450) * sin(r * 0.37) + 13 * sin(k * 2.1 + r),
               4800512 + (k * 90 - 540) * sin(r * 0.37) + (r * 61 % 900 - 450) * cos(r * 0.37) + 13 * cos(k * 1.3 + r))
           order by k), 3857)
from generate_series(1, 40) r, generate_series(0, 12) k
group by r;
create index on osm.roads using gist (geom);

drop table if exists transit.stops cascade;
create table transit.stops (stop_code text primary key, name text, opened_at timestamptz, geom geometry(Point, 3857));
insert into transit.stops
select 'S' || lpad(i::text, 3, '0'), 'Durak ' || i, '2020-01-01T00:00:00Z'::timestamptz + i * interval '1 day',
       -- every second stop lies within 4 units of a tile edge
       ST_SetSRID(ST_MakePoint(
           3600000 + case when i % 2 = 0 then 256 * (1 + i % 3) + (i % 9) - 4.3 else (i * 97) % 1024 end,
           4800000 + case when i % 4 = 0 then 256 * (1 + i % 3) + (i % 7) - 3.1 else (i * 173) % 1024 + 0.4 end), 3857)
from generate_series(1, 80) i;

-- Statistics, so that the estimated extents exist.
analyze mapvolt_acceptance.compass, mapvolt_acceptance.compass_degrees, mapvolt_acceptance.swatches,
    mapvolt_acceptance.stack, mapvolt_acceptance.crossing, mapvolt_acceptance.places, mapvolt_acceptance.border_line,
    mapvolt_acceptance.nothing_here, mapvolt_acceptance."İlçe Sınırı", mapvolt_acceptance.geometry_cases,
    mapvolt_acceptance.curves, mapvolt_acceptance.dimensions, mapvolt_acceptance.without_srid,
    mapvolt_acceptance.other_srid, mapvolt_acceptance.order_forward, mapvolt_acceptance.order_backward,
    mapvolt_acceptance.zigzag, mapvolt_acceptance.gate, mapvolt_acceptance.many_points,
    cadastre.parcels, osm.roads, transit.stops;

reset client_min_messages;
