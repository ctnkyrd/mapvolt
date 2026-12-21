EXPLAIN SELECT "id", "class", "state", "a ""b""", "postgis".ST_AsBinary("geom"::"postgis".geometry) FROM "osm"."roads"
