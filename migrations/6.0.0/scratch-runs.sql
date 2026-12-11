-- The table that holds the ledger of scratch tenants, for a database that existed before 6.0.0.
--
-- A scratch tenant is a short lived tenant the host makes to run something in isolation and removes
-- again. One row names it from before its first write until the last row under it is gone, and the
-- janitor cleans what a dead host left by reading this table. The table is global, like accounts, so
-- there is no tenant_id column: a row belongs to no tenant. It starts empty, and stays empty on a
-- deployment that never starts a scratch run. The document is registered, so db-assert expects the
-- table before the deploy.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/scratch-runs.sql
--
-- Safe to run twice. rollback-scratch-runs.sql drops the table.
-- barako:rerunnable

CREATE TABLE IF NOT EXISTS public.mt_doc_scratch_runs (
    id                  uuid                        NOT NULL,
    data                jsonb                       NOT NULL,
    mt_last_modified    timestamp with time zone    NULL DEFAULT (transaction_timestamp()),
    mt_version          uuid                        NOT NULL DEFAULT (md5(random()::text || clock_timestamp()::text)::uuid),
    mt_dotnet_type      varchar                     NULL,
    CONSTRAINT pkey_mt_doc_scratch_runs_id PRIMARY KEY (id)
);
