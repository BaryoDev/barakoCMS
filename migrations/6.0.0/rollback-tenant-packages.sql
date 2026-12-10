-- Undoes migrations/6.0.0/tenant-packages.sql.
--
-- barako:rerunnable
--
-- WHAT IS LOST: nothing a host reads. A row only says which solution package a tenant runs. The
-- configuration the package applied stays, and the rollback leaves the table in place, so an older
-- host never reads it.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-tenant-packages.sql

SELECT 1;
