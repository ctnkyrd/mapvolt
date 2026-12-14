-- Mapvolt only reads, so it gets a role that can do nothing else.
CREATE ROLE reader LOGIN;
GRANT USAGE ON SCHEMA osm TO reader;
GRANT SELECT ON ALL TABLES IN SCHEMA osm TO reader;
