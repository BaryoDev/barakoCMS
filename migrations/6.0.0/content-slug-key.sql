-- Index contents by slug: a generated column with the entry's type and slug, and an index on it.
--
-- Opening a published entry by its slug, asking for a slug that does not exist, and the check that a
-- new slug is free each read every entry of the type. With the column they read one index entry.
-- Core creates it with a new content table and never adds it to one that is there, because adding a
-- stored column rewrites the table. Without this file an upgraded database answers as before.
--
-- LOCK: the whole table is rewritten and then indexed under an exclusive lock, so nothing can read or
-- write contents until it commits. Stop the API first, as for every upgrade file
-- (docs/migrations.md). The time grows with the table, and it needs free disk for a second copy.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/content-slug-key.sql
--
-- Safe to run twice. rollback-content-slug-key.sql removes it.

-- barako:skip-when: select exists (select 1 from pg_index x join pg_class c on c.oid = x.indexrelid join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relname = 'mt_doc_contents_idx_slug_key' and x.indisvalid)

CREATE OR REPLACE FUNCTION public.barako_slug_key(content_type text, slug text) RETURNS text
    LANGUAGE sql IMMUTABLE PARALLEL SAFE
    AS $$ SELECT left(lower(content_type), 200) || chr(31) || left(lower(slug), 200) $$;
CREATE OR REPLACE FUNCTION public.barako_entry_slug_key(data jsonb) RETURNS text
    LANGUAGE sql IMMUTABLE PARALLEL SAFE
    AS $$
    SELECT public.barako_slug_key(data ->> 'ContentType', (
        SELECT e.value
        FROM jsonb_each(CASE WHEN jsonb_typeof(data -> 'Data') = 'object' THEN data -> 'Data' ELSE '{}'::jsonb END) e
        WHERE lower(e.key) = 'slug' LIMIT 1) #>> '{}')
    $$;
GRANT EXECUTE ON FUNCTION public.barako_slug_key(text, text), public.barako_entry_slug_key(jsonb) TO PUBLIC;
ALTER TABLE public.mt_doc_contents
    ADD COLUMN IF NOT EXISTS slug_key text GENERATED ALWAYS AS (public.barako_entry_slug_key(data)) STORED;
CREATE INDEX IF NOT EXISTS mt_doc_contents_idx_slug_key ON public.mt_doc_contents (tenant_id, slug_key);
ANALYZE public.mt_doc_contents;
