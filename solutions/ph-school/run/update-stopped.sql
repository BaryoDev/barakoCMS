-- An update of the database that was killed goes on in the database for a while, or leaves an index half made, and the next one
-- stops at either. So both are cleared away first. What an update did not finish it does again. See docs/migrations.md in core.
SELECT pg_terminate_backend(pid) FROM pg_locks
WHERE locktype = 'advisory' AND objsubid = 1 AND (classid::bigint << 32) | objid::bigint = 8242026901
    AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
\g /dev/null
SELECT format('DROP INDEX IF EXISTS %s', x.indexrelid::regclass)
FROM pg_index x JOIN pg_class c ON c.oid = x.indexrelid
WHERE NOT x.indisvalid AND c.relnamespace = 'public'::regnamespace
\gexec
