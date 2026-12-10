-- Undoes migrations/6.0.0/workflow-run-used-callback-key-index.sql.
--
-- WHAT IS LOST: nothing. The index only speeds a query up. What this does not undo: a run that waits on a
-- callback keeps its wait, and a release without the callback step runs a Request step that names
-- ResumeOn as a plain request, so it does not park and the callback address is not honoured. Take
-- ResumeOn out of such workflows before the older build starts. The runs that are waiting on a
-- callback are ended by rollback-workflow-run-parked-key-index.sql, which cancels every parked run.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-workflow-run-used-callback-key-index.sql
--
-- Safe to run twice.
-- barako:rerunnable

DROP INDEX IF EXISTS public.mt_doc_workflow_runs_idx_used_callback_key;
