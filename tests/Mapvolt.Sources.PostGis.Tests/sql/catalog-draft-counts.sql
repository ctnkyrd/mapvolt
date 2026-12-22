SELECT EXISTS (SELECT FROM pg_catalog.pg_roles r
               WHERE (r.rolsuper OR r.rolreplication
                      OR r.rolname OPERATOR(pg_catalog.=) ANY ('{pg_execute_server_program,pg_read_server_files,pg_write_server_files}'::pg_catalog.name[]))
                 AND (pg_catalog.pg_has_role(CURRENT_USER, r.oid, 'MEMBER')
                      OR pg_catalog.pg_has_role(SESSION_USER, r.oid, 'MEMBER'))),
       EXISTS (SELECT FROM pg_catalog.pg_roles r
               WHERE (r.rolbypassrls
                      OR r.rolname OPERATOR(pg_catalog.=) ANY ('{pg_maintain,pg_read_all_data}'::pg_catalog.name[]))
                 AND (pg_catalog.pg_has_role(CURRENT_USER, r.oid, 'MEMBER')
                      OR pg_catalog.pg_has_role(SESSION_USER, r.oid, 'MEMBER'))),
       $1 IS NULL OR EXISTS (SELECT FROM pg_catalog.pg_namespace n WHERE n.nspname OPERATOR(pg_catalog.=) $1),
       EXISTS (SELECT FROM pg_catalog.pg_type t
               WHERE t.typname OPERATOR(pg_catalog.=) 'geometry' AND t.typtype OPERATOR(pg_catalog.=) 'b'),
       (SELECT pg_catalog.count(*)
FROM pg_catalog.pg_class c
JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) c.relnamespace
WHERE c.relkind OPERATOR(pg_catalog.=) ANY ('{r,p,f,v,m}'::pg_catalog."char"[]) AND NOT c.relispartition
  AND n.nspname OPERATOR(pg_catalog.<>) 'information_schema'
  AND NOT pg_catalog.starts_with(n.nspname::pg_catalog.text, 'pg_')
  AND ($1 IS NULL OR n.nspname OPERATOR(pg_catalog.=) $1)
  AND NOT EXISTS (SELECT FROM pg_catalog.pg_depend d
                  WHERE d.classid OPERATOR(pg_catalog.=) 'pg_catalog.pg_class'::pg_catalog.regclass
                    AND d.objid OPERATOR(pg_catalog.=) c.oid AND d.deptype OPERATOR(pg_catalog.=) 'e')),
       (SELECT pg_catalog.count(*)
FROM pg_catalog.pg_class c
JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) c.relnamespace
WHERE c.relkind OPERATOR(pg_catalog.=) ANY ('{r,p,f,v,m}'::pg_catalog."char"[]) AND c.relispartition
  AND n.nspname OPERATOR(pg_catalog.<>) 'information_schema'
  AND NOT pg_catalog.starts_with(n.nspname::pg_catalog.text, 'pg_')
  AND ($1 IS NULL OR n.nspname OPERATOR(pg_catalog.=) $1)
  AND NOT EXISTS (SELECT FROM pg_catalog.pg_depend d
                  WHERE d.classid OPERATOR(pg_catalog.=) 'pg_catalog.pg_class'::pg_catalog.regclass
                    AND d.objid OPERATOR(pg_catalog.=) c.oid AND d.deptype OPERATOR(pg_catalog.=) 'e'))
