-- Index over the entries that have a schedule time.
--
-- The scheduled publishing check runs every minute, for each tenant, and asks for the entries whose
-- publish, unpublish or sensitivity time has passed. With no index for that, it reads every entry of
-- the tenant on each check. The index holds only the entries with such a time.
--
-- Marten creates the content table and core adds this index only where that table does not yet
-- exist: the app runs AutoCreate.CreateOnly, which never alters one that is there. Without this file an
-- upgraded database keeps reading every entry on each check.
--
-- CONCURRENTLY so it does not block writes to mt_doc_contents while the table is read. That means it
-- cannot run inside a transaction, and it waits for every transaction older than itself, so run it
-- with the API stopped like every upgrade file (docs/migrations.md). If an earlier attempt was
-- cancelled it leaves an invalid index under this name, which IF NOT EXISTS keeps: drop it with
-- rollback-content-schedule-index.sql and run this file again.
--
--   psql "$DATABASE_URL" -f migrations/6.0.0/content-schedule-index.sql
--
-- Safe to run twice. rollback-content-schedule-index.sql drops it.

-- barako:skip-when: select exists (select 1 from pg_index x join pg_class c on c.oid = x.indexrelid join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relname = 'mt_doc_contents_idx_scheduled' and x.indisvalid)
-- barako:no-transaction

CREATE INDEX CONCURRENTLY IF NOT EXISTS mt_doc_contents_idx_scheduled
    ON public.mt_doc_contents (tenant_id, id)
    WHERE (data ->> 'ScheduledPublishAt') IS NOT NULL
       OR (data ->> 'ScheduledUnpublishAt') IS NOT NULL
       OR (data ->> 'ScheduledSensitivityAt') IS NOT NULL;
