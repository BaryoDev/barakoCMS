-- Undoes migrations/6.0.0/scratch-runs.sql, for a rollback to a release before scratch tenants.
--
-- An earlier release does not declare this table and nothing in it reads the rows.
--
-- WHAT IS LOST: the ledger of scratch tenants, which is empty unless a run was going or a clean up was
-- unfinished. A row left in it means rows may still sit under a slug that starts with cfgtest_, and the
-- earlier release has no janitor to remove them. Check before you drop it:
--
--   select data ->> 'Slug', data ->> 'State' from public.mt_doc_scratch_runs;
--
-- With the new build stopped, a row there is a run that never finished. Start the new build and let
-- its janitor clean it (a pass runs at start), then roll back.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-scratch-runs.sql
--
-- Safe to run twice.

DROP TABLE IF EXISTS public.mt_doc_scratch_runs;
