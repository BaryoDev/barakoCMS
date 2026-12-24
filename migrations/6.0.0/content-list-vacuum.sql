-- Mark the rewritten content table as visible to every reader, after content-list-columns.sql.
--
-- A list counts its total from the list index without reading the entries only for pages of the table
-- that a vacuum has marked. A rewrite leaves none marked, so until this runs, or autovacuum reaches the
-- table, the total still reads the entries.
--
-- VACUUM cannot run inside a transaction. It does not block reads or writes.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 -f migrations/6.0.0/content-list-vacuum.sql
--
-- Safe to run twice.

-- barako:no-transaction
-- barako:rerunnable

VACUUM (ANALYZE) public.mt_doc_contents;
