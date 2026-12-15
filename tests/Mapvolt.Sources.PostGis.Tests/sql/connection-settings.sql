SELECT string_agg(s.name, ', ' ORDER BY s.name) FROM pg_settings s
JOIN (VALUES ('statement_timeout', $1), ('default_transaction_read_only', 'on'), ('DateStyle', 'ISO'), ('IntervalStyle', 'iso_8601'), ('extra_float_digits', '1')) AS w (name, value) ON w.name = s.name
WHERE split_part(s.setting, ',', 1) <> w.value
