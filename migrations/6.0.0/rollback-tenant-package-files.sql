-- Undoes migrations/6.0.0/tenant-package-files.sql.
--
-- barako:rerunnable
--
-- WHAT IS LOST: nothing a host reads. A row keeps the file a tenant installed, for a later release to
-- compare with. The configuration the package applied stays, and the rollback leaves the table in place,
-- so an older host never reads it.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-tenant-package-files.sql

SELECT 1;
