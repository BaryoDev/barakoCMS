-- Undoes migrations/6.0.0/tenant-import-jobs.sql.
--
-- barako:rerunnable
--
-- WHAT IS LOST: nothing a host reads. A row only records an import that ran. The archives are files in
-- the import folder and are not touched. The rollback leaves the table in place, so an older host never
-- reads it.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-tenant-import-jobs.sql

SELECT 1;
