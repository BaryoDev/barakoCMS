-- Undoes migrations/6.0.0/tenant-export-jobs.sql.
--
-- barako:rerunnable
--
-- WHAT IS LOST: nothing a host reads. A row only records an export that ran. The archives are files in
-- the export directory and are not touched. The rollback leaves the table in place, so an older host never
-- reads it.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-tenant-export-jobs.sql

SELECT 1;
