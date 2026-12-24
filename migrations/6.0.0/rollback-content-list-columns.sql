-- Undoes migrations/6.0.0/content-list-columns.sql, for a rollback to a release before it.
--
-- WHAT IS LOST: nothing. The columns are computed from each entry, and content-list-columns.sql builds
-- them again. An older build does not know the columns and refuses to start while they are there. Run
-- rollback-content-slug-key.sql, which removes the slug key, and then this file, both before starting
-- the older image. Then remove the ledger rows from the 6.0 image with db-migrate --forget for
-- core/6.0.0/content-list-columns, core/6.0.0/content-list-vacuum and core/6.0.0/content-slug-key.
--
-- LOCK: dropping the columns takes an exclusive lock for a moment. It does not rewrite the table. Stop
-- the API first.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-content-list-columns.sql
--
-- Safe to run twice.
-- barako:rerunnable

DROP INDEX IF EXISTS public.mt_doc_contents_idx_list;
ALTER TABLE public.mt_doc_contents
    DROP COLUMN IF EXISTS list_type,
    DROP COLUMN IF EXISTS list_status,
    DROP COLUMN IF EXISTS list_sensitivity,
    DROP COLUMN IF EXISTS list_created;
DROP FUNCTION IF EXISTS public.barako_list_created(text);
