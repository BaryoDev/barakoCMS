-- Undoes migrations/6.0.0/import-stored-sheets.sql, for a rollback to a release before analyze kept files.
--
-- An earlier release does not declare this table and nothing in it reads the rows. Its two indexes go
-- with the table.
--
-- WHAT IS LOST: every spreadsheet analyze kept and nobody has imported yet, at most the last 24 hours
-- of analyses. Nothing else is touched. After the rollback an analyze answers without an id, and a
-- sheet is imported by sending the file with the request, as before.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-import-stored-sheets.sql
--
-- Safe to run twice.

DROP TABLE IF EXISTS public.mt_doc_import_stored_sheets;
