BEGIN READ ONLY;
SET LOCAL search_path = pg_catalog, "postgis", pg_temp;
SELECT "postgis".ST_XMin(e::"postgis".box3d), "postgis".ST_YMin(e::"postgis".box3d), "postgis".ST_XMax(e::"postgis".box3d), "postgis".ST_YMax(e::"postgis".box3d)
FROM (SELECT "postgis".ST_EstimatedExtent($1, $2, $3) AS e) s;
COMMIT
