-- Undoes migrations/6.0.0/action-link-use-content-id-index.sql, for a rollback to a release before it.
--
-- WHAT IS LOST: nothing. The index only speeds a query up. An older build does not declare it, so a
-- schema check there would list it as extra. The ContentId and Transition a confirmed link stored stay
-- in the marks, where an older build ignores them.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-action-link-use-content-id-index.sql
--
-- Safe to run twice.
-- barako:rerunnable

DROP INDEX IF EXISTS public.mt_doc_action_link_uses_idx_content_id;
