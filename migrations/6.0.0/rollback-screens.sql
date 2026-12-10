-- Undoes migrations/6.0.0/screens.sql, for a rollback to a release before stored screens.
--
-- An earlier release does not declare this table and nothing in it reads the rows.
--
-- WHAT IS LOST: every stored screen, in every tenant. The content types, roles and entries a screen
-- points at are not touched. A screen is cheap to store again, so keep the list from
-- GET /api/screens?all=true if the screens are worth keeping.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-screens.sql
--
-- Safe to run twice.

DROP TABLE IF EXISTS public.mt_doc_screens;
