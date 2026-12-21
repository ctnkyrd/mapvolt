SELECT EXISTS (SELECT FROM pg_catalog.pg_namespace n
               CROSS JOIN LATERAL pg_catalog.aclexplode(COALESCE(n.nspacl, pg_catalog.acldefault('n', n.nspowner))) a
               WHERE n.nspname OPERATOR(pg_catalog.=) $1 AND a.grantee OPERATOR(pg_catalog.=) 0
                 AND a.privilege_type OPERATOR(pg_catalog.=) 'CREATE'),
       (SELECT pg_catalog.array_agg(w.name ORDER BY w.name) FROM (
          SELECT r.rolname::pg_catalog.text AS name
          FROM pg_catalog.pg_roles r CROSS JOIN pg_catalog.pg_namespace n
          WHERE n.nspname OPERATOR(pg_catalog.=) $1 AND NOT r.rolsuper
            AND pg_catalog.has_schema_privilege(r.oid, n.oid, 'CREATE')
            AND NOT pg_catalog.pg_has_role(r.oid, n.nspowner, 'USAGE')
          ORDER BY r.rolname LIMIT 6) w)
