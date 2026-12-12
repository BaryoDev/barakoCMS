-- Index action_link_uses on the entry a confirmed link moved, for the marks that name one.
--
-- A Wait step set to ActionLink parks its run until a link for a named transition of an entry is
-- confirmed. Each time that entry makes a transition, the runs waiting on it ask whether a confirmed
-- link matches, with one read by the entry's id. Without an index that read scans every confirmed link
-- of the tenant, and the marks are kept for as long as the links could have been used. The index holds
-- only the marks that name an entry, so the ones stored before the column was kept add nothing to it.
-- Core declares it, and Marten creates it only where the table does not yet exist: the app runs
-- AutoCreate.CreateOnly, which adds a missing object and never alters one that is there. Without this
-- file an upgraded database still answers, but every such read scans the tenant's marks.
--
-- CONCURRENTLY so it does not block writes to mt_doc_action_link_uses while it is built. That means it
-- cannot run inside a transaction, and it waits for every transaction older than itself, so run it with
-- the API stopped like every upgrade file (docs/migrations.md). If an earlier attempt was cancelled it
-- leaves an invalid index under this name, which IF NOT EXISTS keeps: drop it with
-- rollback-action-link-use-content-id-index.sql and run this file again.
--
--   psql "$DATABASE_URL" -f migrations/6.0.0/action-link-use-content-id-index.sql
--
-- Safe to run twice. rollback-action-link-use-content-id-index.sql drops it.

-- barako:skip-when: select exists (select 1 from pg_index x join pg_class c on c.oid = x.indexrelid join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relname = 'mt_doc_action_link_uses_idx_content_id' and x.indisvalid)
-- barako:no-transaction

CREATE INDEX CONCURRENTLY IF NOT EXISTS mt_doc_action_link_uses_idx_content_id
    ON public.mt_doc_action_link_uses USING btree ((CAST(data ->> 'ContentId' as uuid)), tenant_id)
    WHERE (data ->> 'ContentId') IS NOT NULL;
