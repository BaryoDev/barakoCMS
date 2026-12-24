-- Undoes migrations/6.0.0/content-slug-key.sql, for a rollback to a release before it.
--
-- WHAT IS LOST: nothing. The column is computed from each entry, and content-slug-key.sql builds it
-- again. An older build does not know the column and refuses to start while it is there.
-- content-list-columns.sql adds the slug key too, together with four list columns, so run
-- rollback-content-list-counts.sql, this file and then rollback-content-list-columns.sql, all before
-- starting the older image. Then remove the ledger rows from the 6.0 image with db-migrate --forget for
-- core/6.0.0/content-list-columns, core/6.0.0/content-list-counts, core/6.0.0/content-list-vacuum and
-- core/6.0.0/content-slug-key.
--
-- LOCK: dropping the column takes an exclusive lock for a moment. It does not rewrite the table. Stop
-- the API first.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-content-slug-key.sql
--
-- Safe to run twice.
-- barako:rerunnable

DROP INDEX IF EXISTS public.mt_doc_contents_idx_slug_key;
ALTER TABLE public.mt_doc_contents DROP COLUMN IF EXISTS slug_key;
DROP FUNCTION IF EXISTS public.barako_entry_slug_key(jsonb);
DROP FUNCTION IF EXISTS public.barako_slug_key(text, text);
