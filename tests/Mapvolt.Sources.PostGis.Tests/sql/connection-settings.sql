SELECT pg_catalog.string_agg(s.name, ', ' ORDER BY s.name) FROM pg_catalog.pg_settings s
JOIN (VALUES ('statement_timeout', $1), ('default_transaction_read_only', 'on'), ('DateStyle', 'ISO'), ('IntervalStyle', 'iso_8601'), ('extra_float_digits', '1'), ('search_path', 'pg_catalog,pg_temp')) AS w (name, value) ON w.name OPERATOR(pg_catalog.=) s.name
WHERE CASE WHEN w.name OPERATOR(pg_catalog.=) 'search_path' THEN s.setting ELSE pg_catalog.split_part(s.setting, ',', 1) END OPERATOR(pg_catalog.<>) w.value
