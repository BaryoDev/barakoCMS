-- Undoes migrations/6.0.0/workflow-execution-log.sql.
--
-- barako:rerunnable
--
-- WHAT IS LOST: nothing. The rollback leaves the table in place, and an older host creates or reads
-- it as it always did.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-workflow-execution-log.sql

SELECT 1;
