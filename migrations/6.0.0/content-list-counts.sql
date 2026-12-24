-- Keep the total of each plain public list in a small table, so it is read and not counted.
--
-- content-list-columns.sql answers a page from its index and still counts every listed entry for the
-- total. This file adds barako_list_counts, one count for each tenant, type and sensitivity of the
-- published Public and Members entries, kept by triggers on the content table in the transaction of
-- each write. Core creates the same with a new content table. Without this file an upgraded database
-- counts as before, and answers the same.
--
-- Run it after content-list-columns.sql, whose columns it reads.
--
-- LOCK: writes of contents wait from the first statement to the commit, while every entry is counted
-- once. It does not rewrite the table. With the tenant wall on, row security is lifted for that count
-- and put back in the same transaction, which also holds reads of contents until then. Stop the API
-- first, as for every upgrade file (docs/migrations.md).
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/content-list-counts.sql
--
-- Run it as the role that owns mt_doc_contents. Safe to run twice. rollback-content-list-counts.sql
-- removes it all.
-- barako:rerunnable

-- First, so no entry is written between the count and the triggers. LOCK also fails outside a
-- transaction, where the two could not be one.
LOCK TABLE public.mt_doc_contents IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE IF NOT EXISTS public.barako_list_counts (
    tenant_id varchar NOT NULL,
    list_type text NOT NULL,
    list_sensitivity integer NOT NULL,
    slot integer NOT NULL,
    n bigint NOT NULL,
    PRIMARY KEY (tenant_id, list_type, list_sensitivity, slot)
) WITH (fillfactor = 50);

CREATE OR REPLACE FUNCTION public.barako_list_counts_slot() RETURNS integer
    LANGUAGE plpgsql VOLATILE AS $$
DECLARE
    kept integer;
    candidate integer;
BEGIN
    -- Repeatable read cannot update a row another transaction has changed, so it gets its own.
    IF current_setting('transaction_isolation') NOT IN ('read committed', 'read uncommitted') THEN
        RETURN -pg_backend_pid();
    END IF;
    -- Only a hint: ROLLBACK TO SAVEPOINT undoes the setting together with the lock.
    kept := nullif(current_setting('barako.list_count_slot', true), '')::integer;
    IF kept IS NOT NULL AND pg_try_advisory_xact_lock(1112689475, kept) THEN
        RETURN kept;
    END IF;
    -- Never wait: a waiting writer could deadlock with the one it waits for.
    FOR i IN 0 .. 255 LOOP
        candidate := CASE WHEN i < 16 THEN (pg_backend_pid() + i) % 16
            ELSE 16 + (pg_backend_pid() + i) % 240 END;
        IF pg_try_advisory_xact_lock(1112689475, candidate) THEN
            PERFORM set_config('barako.list_count_slot', candidate::text, true);
            RETURN candidate;
        END IF;
    END LOOP;
    RETURN -pg_backend_pid();
END $$;
GRANT EXECUTE ON FUNCTION public.barako_list_counts_slot() TO PUBLIC;

CREATE OR REPLACE FUNCTION public.barako_list_counts_insert() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO public.barako_list_counts AS c (tenant_id, list_type, list_sensitivity, slot, n)
    SELECT tenant_id, list_type, list_sensitivity, public.barako_list_counts_slot(), count(*)
    FROM new_rows WHERE list_status = 1 AND list_sensitivity IN (0, 3) AND list_type IS NOT NULL
    GROUP BY tenant_id, list_type, list_sensitivity ORDER BY 1, 2, 3
    ON CONFLICT (tenant_id, list_type, list_sensitivity, slot) DO UPDATE SET n = c.n + excluded.n;
    RETURN NULL;
END $$;

CREATE OR REPLACE FUNCTION public.barako_list_counts_delete() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO public.barako_list_counts AS c (tenant_id, list_type, list_sensitivity, slot, n)
    SELECT tenant_id, list_type, list_sensitivity, public.barako_list_counts_slot(), -count(*)
    FROM old_rows WHERE list_status = 1 AND list_sensitivity IN (0, 3) AND list_type IS NOT NULL
    GROUP BY tenant_id, list_type, list_sensitivity ORDER BY 1, 2, 3
    ON CONFLICT (tenant_id, list_type, list_sensitivity, slot) DO UPDATE SET n = c.n + excluded.n;
    RETURN NULL;
END $$;

CREATE OR REPLACE FUNCTION public.barako_list_counts_update() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO public.barako_list_counts AS c (tenant_id, list_type, list_sensitivity, slot, n)
    SELECT k.tenant_id, k.list_type, k.list_sensitivity, public.barako_list_counts_slot(), sum(k.d)
    FROM (SELECT tenant_id, list_type, list_sensitivity, 1 AS d FROM new_rows WHERE list_status = 1 AND list_sensitivity IN (0, 3) AND list_type IS NOT NULL
          UNION ALL
          SELECT tenant_id, list_type, list_sensitivity, -1 FROM old_rows WHERE list_status = 1 AND list_sensitivity IN (0, 3) AND list_type IS NOT NULL) k
    GROUP BY k.tenant_id, k.list_type, k.list_sensitivity HAVING sum(k.d) <> 0 ORDER BY 1, 2, 3
    ON CONFLICT (tenant_id, list_type, list_sensitivity, slot) DO UPDATE SET n = c.n + excluded.n;
    RETURN NULL;
END $$;

CREATE OR REPLACE FUNCTION public.barako_list_counts_truncate() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    -- TRUNCATE and not DELETE: row security does not filter it, and truncate removes every tenant.
    TRUNCATE public.barako_list_counts;
    RETURN NULL;
END $$;

DROP TRIGGER IF EXISTS barako_list_counts_ins ON public.mt_doc_contents;
CREATE TRIGGER barako_list_counts_ins AFTER INSERT ON public.mt_doc_contents REFERENCING NEW TABLE AS new_rows
    FOR EACH STATEMENT EXECUTE FUNCTION public.barako_list_counts_insert();
DROP TRIGGER IF EXISTS barako_list_counts_upd ON public.mt_doc_contents;
CREATE TRIGGER barako_list_counts_upd AFTER UPDATE ON public.mt_doc_contents REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
    FOR EACH STATEMENT EXECUTE FUNCTION public.barako_list_counts_update();
DROP TRIGGER IF EXISTS barako_list_counts_del ON public.mt_doc_contents;
CREATE TRIGGER barako_list_counts_del AFTER DELETE ON public.mt_doc_contents REFERENCING OLD TABLE AS old_rows
    FOR EACH STATEMENT EXECUTE FUNCTION public.barako_list_counts_delete();
DROP TRIGGER IF EXISTS barako_list_counts_trunc ON public.mt_doc_contents;
CREATE TRIGGER barako_list_counts_trunc AFTER TRUNCATE ON public.mt_doc_contents
    FOR EACH STATEMENT EXECUTE FUNCTION public.barako_list_counts_truncate();

-- A data-only restore loads the counts before the entries, whose triggers then count each again.
-- The depth is 0 for a statement sent to this table and 1 for the content triggers' own.
-- After the content table's triggers, so a rerun locks content first, as readers and writers do.
CREATE OR REPLACE FUNCTION public.barako_list_counts_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RETURN NULL;
END $$;
DROP TRIGGER IF EXISTS barako_list_counts_guard ON public.barako_list_counts;
CREATE TRIGGER barako_list_counts_guard BEFORE INSERT OR UPDATE ON public.barako_list_counts FOR EACH ROW
    WHEN (pg_trigger_depth() = 0 AND current_setting('barako.list_count_rebuild', true) IS DISTINCT FROM 'on')
    EXECUTE FUNCTION public.barako_list_counts_guard();

CREATE OR REPLACE FUNCTION public.barako_list_counts_rebuild() RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    content_forced boolean;
    counts_forced boolean;
BEGIN
    IF current_setting('transaction_isolation') NOT IN ('read committed', 'read uncommitted') THEN
        RAISE EXCEPTION 'barako_list_counts_rebuild() needs read committed, to count what committed before its lock';
    END IF;
    SELECT relforcerowsecurity INTO content_forced FROM pg_class WHERE oid = 'public.mt_doc_contents'::regclass;
    SELECT relforcerowsecurity INTO counts_forced FROM pg_class WHERE oid = 'public.barako_list_counts'::regclass;
    -- Content first, as readers and writers take it. Either lock stops writes and a second rebuild.
    IF content_forced THEN
        ALTER TABLE public.mt_doc_contents NO FORCE ROW LEVEL SECURITY;
    ELSE
        LOCK TABLE public.mt_doc_contents IN SHARE ROW EXCLUSIVE MODE;
    END IF;
    IF counts_forced THEN
        ALTER TABLE public.barako_list_counts NO FORCE ROW LEVEL SECURITY;
    END IF;
    -- A role the policy still binds would count one tenant or none and store that.
    IF row_security_active('public.mt_doc_contents') OR row_security_active('public.barako_list_counts') THEN
        RAISE EXCEPTION 'barako_list_counts_rebuild() cannot see every tenant''s entries as role %. Run it as the owner of public.mt_doc_contents. Nothing was changed.', current_user;
    END IF;
    DELETE FROM public.barako_list_counts;
    -- The guard lets the rebuild's rows in by this, for this transaction and no longer.
    PERFORM set_config('barako.list_count_rebuild', 'on', true);
    INSERT INTO public.barako_list_counts (tenant_id, list_type, list_sensitivity, slot, n)
    SELECT tenant_id, list_type, list_sensitivity, 0, count(*)
    FROM public.mt_doc_contents WHERE list_status = 1 AND list_sensitivity IN (0, 3) AND list_type IS NOT NULL
    GROUP BY tenant_id, list_type, list_sensitivity;
    PERFORM set_config('barako.list_count_rebuild', '', true);
    IF content_forced THEN
        ALTER TABLE public.mt_doc_contents FORCE ROW LEVEL SECURITY;
    END IF;
    IF counts_forced THEN
        ALTER TABLE public.barako_list_counts FORCE ROW LEVEL SECURITY;
    END IF;
END $$;

-- The role that writes entries writes these rows too, and it owns the content table. The functions
-- go with the table, so that role can run this file again.
DO $owner$
DECLARE
    content_owner name := (SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'public.mt_doc_contents'::regclass);
    f regprocedure;
BEGIN
    IF content_owner <> (SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'public.barako_list_counts'::regclass) THEN
        EXECUTE format('ALTER TABLE public.barako_list_counts OWNER TO %I', content_owner);
    END IF;
    FOR f IN
        SELECT p.oid FROM pg_proc p
        WHERE p.pronamespace = 'public'::regnamespace
          AND p.proname IN ('barako_list_counts_guard', 'barako_list_counts_slot', 'barako_list_counts_insert',
              'barako_list_counts_update', 'barako_list_counts_delete', 'barako_list_counts_truncate',
              'barako_list_counts_rebuild')
          AND pg_get_userbyid(p.proowner) <> content_owner
    LOOP
        EXECUTE format('ALTER FUNCTION %s OWNER TO %I', f, content_owner);
    END LOOP;
END
$owner$;

-- Counted after the triggers are in, under the lock above.
SELECT public.barako_list_counts_rebuild();

-- The tenant policy the content table has, copied, or none where it has none. A later start with the
-- tenant wall turned on or off changes both.
DO $policy$
DECLARE
    donor record;
BEGIN
    SELECT p.permissive, p.roles, p.cmd, p.qual, p.with_check, c.relforcerowsecurity
    INTO donor
    FROM pg_policies p
    JOIN pg_class c ON c.oid = 'public.mt_doc_contents'::regclass
    WHERE p.schemaname = 'public' AND p.tablename = 'mt_doc_contents' AND p.policyname = 'marten_tenant_isolation';

    IF NOT FOUND THEN
        DROP POLICY IF EXISTS marten_tenant_isolation ON public.barako_list_counts;
        ALTER TABLE public.barako_list_counts NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE public.barako_list_counts DISABLE ROW LEVEL SECURITY;
    ELSE
        DROP POLICY IF EXISTS marten_tenant_isolation ON public.barako_list_counts;
        EXECUTE format(
            'CREATE POLICY marten_tenant_isolation ON public.barako_list_counts AS %s FOR %s TO %s USING (%s) WITH CHECK (%s)',
            donor.permissive, donor.cmd,
            (SELECT string_agg(CASE WHEN r = 'public' THEN 'PUBLIC' ELSE quote_ident(r) END, ', ') FROM unnest(donor.roles) AS r),
            donor.qual, coalesce(donor.with_check, donor.qual));
        ALTER TABLE public.barako_list_counts ENABLE ROW LEVEL SECURITY;
        IF donor.relforcerowsecurity THEN
            ALTER TABLE public.barako_list_counts FORCE ROW LEVEL SECURITY;
        END IF;
    END IF;
END
$policy$;
