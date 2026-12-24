-- Read plain public lists from an index, and look an entry up by its slug from one.
--
-- A list with no filter, no sort and no near reads the page and counts the total by reading every
-- entry of the type. These four columns copy an entry's type, status, sensitivity and creation time,
-- and the index over them answers both without reading the entries. Core creates them with a new
-- content table and never adds them to one that is there, because adding a stored column rewrites the
-- table. Without this file an upgraded database answers as before.
--
-- The slug key of content-slug-key.sql is added here too, so an upgrade from 5.x rewrites the table
-- once. That file is then recorded as already done. A database that already ran it keeps its column
-- and gets the four list columns.
--
-- LOCK: the whole table is rewritten and then indexed under an exclusive lock, so nothing can read or
-- write contents until it commits. Stop the API first, as for every upgrade file
-- (docs/migrations.md). The time grows with the table, and it needs free disk for a second copy.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/content-list-columns.sql
--
-- Then run content-list-vacuum.sql. Safe to run twice. rollback-content-list-columns.sql removes the
-- list columns, and rollback-content-slug-key.sql the slug key.

-- barako:skip-when: select (select count(*) from pg_index x join pg_class c on c.oid = x.indexrelid join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relname in ('mt_doc_contents_idx_slug_key', 'mt_doc_contents_idx_list') and x.indisvalid) = 2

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
CREATE OR REPLACE FUNCTION public.barako_list_created(value text) RETURNS timestamp
    LANGUAGE sql IMMUTABLE PARALLEL SAFE
    AS $$ SELECT value::timestamp $$;
GRANT EXECUTE ON FUNCTION public.barako_list_created(text) TO PUBLIC;
ALTER TABLE public.mt_doc_contents
    ADD COLUMN IF NOT EXISTS slug_key text GENERATED ALWAYS AS (public.barako_entry_slug_key(data)) STORED,
    ADD COLUMN IF NOT EXISTS list_type text GENERATED ALWAYS AS (data ->> 'ContentType') STORED,
    ADD COLUMN IF NOT EXISTS list_status integer GENERATED ALWAYS AS (CAST(data ->> 'Status' AS integer)) STORED,
    ADD COLUMN IF NOT EXISTS list_sensitivity integer GENERATED ALWAYS AS (
        CASE WHEN data ->> 'Sensitivity' ~ '^[0-9]{1,9}$' THEN CAST(data ->> 'Sensitivity' AS integer) END) STORED,
    ADD COLUMN IF NOT EXISTS list_created timestamp GENERATED ALWAYS AS (public.barako_list_created(data ->> 'CreatedAt')) STORED;
CREATE INDEX IF NOT EXISTS mt_doc_contents_idx_slug_key ON public.mt_doc_contents (tenant_id, slug_key);
CREATE INDEX IF NOT EXISTS mt_doc_contents_idx_list ON public.mt_doc_contents
    (tenant_id, list_type, list_status, list_created DESC, id) INCLUDE (list_sensitivity);
ANALYZE public.mt_doc_contents;
