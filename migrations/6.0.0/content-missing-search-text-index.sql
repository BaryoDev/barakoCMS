-- Index over the entries that have no search text.
--
-- Every start fills the search text of entries that lack it. Without this index, finding that none do
-- reads every entry of the default tenant: seconds, or longer than the command timeout, at a million
-- entries. The index holds only the entries with nothing filled, so it is empty on most sites.
-- Marten creates the content table and core adds this index only where that table does not yet
-- exist: the app runs AutoCreate.CreateOnly, which never alters one that is there. Without this file an
-- upgraded database keeps the slow check at every start, which on a large site can pass the command
-- timeout and fail the seed.
--
-- CONCURRENTLY so it does not block writes to mt_doc_contents while the table is read. That means it
-- cannot run inside a transaction, and it waits for every transaction older than itself, so run it
-- with the API stopped like every upgrade file (docs/migrations.md). If an earlier attempt was
-- cancelled it leaves an invalid index under this name, which IF NOT EXISTS keeps: drop it with
-- rollback-content-missing-search-text-index.sql and run this file again.
--
--   psql "$DATABASE_URL" -f migrations/6.0.0/content-missing-search-text-index.sql
--
-- Safe to run twice. rollback-content-missing-search-text-index.sql drops it.

-- barako:skip-when: select exists (select 1 from pg_index x join pg_class c on c.oid = x.indexrelid join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relname = 'mt_doc_contents_idx_no_search_text' and x.indisvalid)
-- barako:no-transaction

CREATE INDEX CONCURRENTLY IF NOT EXISTS mt_doc_contents_idx_no_search_text
    ON public.mt_doc_contents (tenant_id, id) WHERE (data ->> 'SearchText') IS NULL;
