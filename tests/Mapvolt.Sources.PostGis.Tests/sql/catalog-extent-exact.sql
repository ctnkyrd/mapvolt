SELECT "postgis".ST_XMin(e::"postgis".box3d), "postgis".ST_YMin(e::"postgis".box3d), "postgis".ST_XMax(e::"postgis".box3d), "postgis".ST_YMax(e::"postgis".box3d)
FROM (SELECT "postgis".ST_Extent("geom"::"postgis".geometry) AS e FROM "osm"."roads") s
