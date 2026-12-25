-- Undoes the search-signatures command, so the database has no fast search objects. The command has no
-- migration file, so there is no ledger row to forget.
--
-- WHAT IS LOST: nothing. The signatures are computed from the entries, and search-signatures computes
-- them again.
--
-- LOCK: dropping the triggers takes an exclusive lock on mt_doc_contents for a moment. Stop the API
-- first, every node of it. If this file runs while an API that found the tables at start is up, every
-- save that creates or changes an entry fails until that API is restarted.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-content-search.sql
--
-- Safe to run twice, and on a database the command never ran on.
-- barako:rerunnable

DROP TRIGGER IF EXISTS barako_search_sigs_ins ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_search_sigs_upd ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_search_sigs_del ON public.mt_doc_contents;
DROP TRIGGER IF EXISTS barako_search_sigs_trunc ON public.mt_doc_contents;
DROP TABLE IF EXISTS public.barako_search_sigs, public.barako_search_state;
DROP FUNCTION IF EXISTS public.barako_search_sigs_upsert(), public.barako_search_sigs_delete(),
    public.barako_search_sigs_truncate(), public.barako_search_sigs_rebuild();
