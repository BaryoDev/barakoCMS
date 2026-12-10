-- Undoes migrations/6.0.0/ai-reindex-jobs.sql, for a rollback to a release before reindexing ran in the background.
--
-- An earlier release does not declare this table and nothing in it reads the rows.
--
-- WHAT IS LOST: the status of every reindex still kept, which is its counts and its cursor. The vectors a job
-- wrote are not touched. A reindex that has not finished does not go on.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-ai-reindex-jobs.sql
--
-- Safe to run twice.

DROP TABLE IF EXISTS public.mt_doc_ai_reindex_jobs;
