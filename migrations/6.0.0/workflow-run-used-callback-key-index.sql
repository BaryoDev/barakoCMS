-- Index workflow_runs on the key of the callback that last ended a run's wait, for the runs that have one.
--
-- A Request step that resumes on a callback is called back at a one-time address, and a repeat of that
-- call is answered 200 without changing anything. The route finds the run by the hash of the address,
-- so it reads by this key on every call, found or not. The index holds only the runs that had a callback
-- step ended, so it stays small however many runs have finished, and the read goes straight to them.
-- Core declares it, and Marten creates it only where the table does not yet exist: the app runs
-- AutoCreate.CreateOnly, which adds a missing object and never alters one that is there. Without this
-- file an upgraded database still answers, but every callback reads every run.
--
-- CONCURRENTLY so it does not block writes to mt_doc_workflow_runs while a long history is read. That
-- means it cannot run inside a transaction, and it waits for every transaction older than itself, so
-- run it with the API stopped like every upgrade file (docs/migrations.md). If an earlier attempt was
-- cancelled it leaves an invalid index under this name, which IF NOT EXISTS keeps: drop it with
-- rollback-workflow-run-used-callback-key-index.sql and run this file again.
--
--   psql "$DATABASE_URL" -f migrations/6.0.0/workflow-run-used-callback-key-index.sql
--
-- Safe to run twice. rollback-workflow-run-used-callback-key-index.sql drops it.

-- barako:skip-when: select exists (select 1 from pg_index x join pg_class c on c.oid = x.indexrelid join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relname = 'mt_doc_workflow_runs_idx_used_callback_key' and x.indisvalid)
-- barako:no-transaction

CREATE INDEX CONCURRENTLY IF NOT EXISTS mt_doc_workflow_runs_idx_used_callback_key
    ON public.mt_doc_workflow_runs USING btree ((data ->> 'UsedCallbackKey'), tenant_id)
    WHERE (data ->> 'UsedCallbackKey') IS NOT NULL;
