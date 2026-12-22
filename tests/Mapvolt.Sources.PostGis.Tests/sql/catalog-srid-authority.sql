SELECT s.auth_name::pg_catalog.text, s.auth_srid::pg_catalog.int4
FROM "postgis".spatial_ref_sys AS s
WHERE s.srid OPERATOR(pg_catalog.=) $1::pg_catalog.int4
