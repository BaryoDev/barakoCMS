-- Undoes migrations/6.0.0/import-jobs.sql, for a rollback to a release before imports ran in the background.
--
-- An earlier release does not declare this table and nothing in it reads the rows.
--
-- WHAT IS LOST: the status of every background import still kept, which is the job's counts and the rows
-- it refused, for the retention window at most. The entries a job wrote are not touched. An import that
-- has not finished does not go on, and the sheet it holds stays until its 24 hours are up.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-import-jobs.sql
--
-- Safe to run twice.

DROP TABLE IF EXISTS public.mt_doc_import_jobs;
