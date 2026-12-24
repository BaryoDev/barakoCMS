-- Undoes migrations/6.0.0/content-list-counts.sql, so a public list counts its total again.
--
-- WHAT IS LOST: nothing. The totals are computed from the entries, and content-list-counts.sql counts
-- them again. Before a rollback to a release earlier than 6.0, run this file, then
-- rollback-content-list-columns.sql. Then remove the ledger row from the 6.0 image with
-- db-migrate --forget core/6.0.0/content-list-counts, or the next db-migrate skips the file.
--
-- LOCK: dropping the triggers takes an exclusive lock on mt_doc_contents for a moment. Stop the API
-- first. An API that is running reads totals from the table this file drops, and its lists fail until
-- it is restarted.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-content-list-counts.sql
--
-- Safe to run twice.
-- barako:rerunnable

DROP TRIGGER IF EXISTS barako_list_counts_ins ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_list_counts_upd ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_list_counts_del ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_list_counts_trunc ON public.mt_doc_contents;
DROP TABLE IF EXISTS public.barako_list_counts;
DROP FUNCTION IF EXISTS public.barako_list_counts_insert(), public.barako_list_counts_update(),
    public.barako_list_counts_delete(), public.barako_list_counts_truncate(),
    public.barako_list_counts_rebuild(), public.barako_list_counts_slot(), public.barako_list_counts_guard();
