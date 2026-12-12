-- Index workflow_runs on the key a parked run waits on, for the runs that are parked.
--
-- A Wait step parks its run, and an entry changing state or one of its fields changing wakes the runs
-- parked on that entry with one read by the entry's key. That read is made for every content update
-- and every field job event of every tenant, whether or not a run waits, so it has to be an index
-- probe. The index holds only the parked runs, so it stays small however many runs have finished, and
-- the read goes straight to them. Core declares it, and Marten creates it only where the table does
-- not yet exist: the app runs AutoCreate.CreateOnly, which adds a missing object and never alters one
-- that is there. Without this file an upgraded database still answers, but every content update reads
-- every run.
--
-- CONCURRENTLY so it does not block writes to mt_doc_workflow_runs while a long history is read. That
-- means it cannot run inside a transaction, and it waits for every transaction older than itself, so
-- run it with the API stopped like every upgrade file (docs/migrations.md). If an earlier attempt was
-- cancelled it leaves an invalid index under this name, which IF NOT EXISTS keeps: drop it with
-- rollback-workflow-run-parked-key-index.sql and run this file again.
--
--   psql "$DATABASE_URL" -f migrations/6.0.0/workflow-run-parked-key-index.sql
--
-- Safe to run twice. rollback-workflow-run-parked-key-index.sql drops it.

-- barako:skip-when: select exists (select 1 from pg_index x join pg_class c on c.oid = x.indexrelid join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relname = 'mt_doc_workflow_runs_idx_parked_key' and x.indisvalid)
-- barako:no-transaction

CREATE INDEX CONCURRENTLY IF NOT EXISTS mt_doc_workflow_runs_idx_parked_key
    ON public.mt_doc_workflow_runs USING btree ((data ->> 'ParkedKey'), tenant_id)
    WHERE (data ->> 'ParkedKey') IS NOT NULL;
