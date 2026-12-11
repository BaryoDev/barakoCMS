-- Undoes migrations/6.0.0/config-test-cases.sql, for a rollback to a release before stored test cases.
--
-- An earlier release does not declare this table and nothing in it reads the rows.
--
-- WHAT IS LOST: every stored test case, in every tenant. The content types, workflows and entries a case
-- names are not touched. A case is cheap to store again, so keep the tests section of
-- GET /api/config/export?sections=tests if the cases are worth keeping.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-config-test-cases.sql
--
-- Safe to run twice.

DROP TABLE IF EXISTS public.mt_doc_config_test_cases;
