-- Undoes migrations/6.0.0/content-list-columns.sql, for a rollback to a release before it.
--
-- WHAT IS LOST: nothing. The columns are computed from each entry, and content-list-columns.sql builds
-- them again. An older build does not know the columns and refuses to start while they are there. Run
-- rollback-content-slug-key.sql, which removes the slug key, and then this file, both before starting
-- the older image. Then remove the ledger rows from the 6.0 image with db-migrate --forget for
-- core/6.0.0/content-list-columns, core/6.0.0/content-list-counts, core/6.0.0/content-list-vacuum and
-- core/6.0.0/content-slug-key.
--
-- The triggers of content-list-counts.sql read these columns, so they are dropped here too: left in
-- place, every write of an entry would fail. rollback-content-list-counts.sql removes the rest.
-- The fast search objects read the columns too, so all of them are dropped here, the same ones
-- rollback-content-search.sql drops.
--
-- LOCK: dropping the columns takes an exclusive lock for a moment. It does not rewrite the table. Stop
-- the API first, every node of it. This file drops the fast search tables, so if it runs while an API
-- that found them at start is up, every save that creates or changes an entry fails until that API is
-- restarted.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-content-list-columns.sql
--
-- Safe to run twice.
-- barako:rerunnable

DROP TRIGGER IF EXISTS barako_list_counts_ins ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_list_counts_upd ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_list_counts_del ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_list_counts_trunc ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_search_sigs_ins ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_search_sigs_upd ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_search_sigs_del ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_search_sigs_trunc ON public.mt_doc_contents;
DROP TABLE IF EXISTS public.barako_search_sigs, public.barako_search_state;
DROP FUNCTION IF EXISTS public.barako_search_sigs_upsert(), public.barako_search_sigs_delete(),
    public.barako_search_sigs_truncate(), public.barako_search_sigs_rebuild();
DROP INDEX IF EXISTS public.mt_doc_contents_idx_list;
ALTER TABLE public.mt_doc_contents
    DROP COLUMN IF EXISTS list_type,
    DROP COLUMN IF EXISTS list_status,
    DROP COLUMN IF EXISTS list_sensitivity,
    DROP COLUMN IF EXISTS list_created;
DROP FUNCTION IF EXISTS public.barako_list_created(text);
