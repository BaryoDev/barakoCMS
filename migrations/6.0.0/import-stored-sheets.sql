-- The table of spreadsheets the Import module's analyze keeps, for a database that existed before 6.0.0.
--
-- Analyze keeps the uploaded file for 24 hours under a random id, so the import can name it instead of
-- receiving it again. One row per kept file, in the tenant that analyzed it: tenant_id leads the
-- primary key, and the file is in the data column. The module's own sweep deletes a row once its time
-- is up, and an import deletes it in the transaction that commits its rows. The document is registered, so db-assert
-- expects the table before the deploy. The table starts empty.
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/import-stored-sheets.sql
--
-- Safe to run twice. rollback-import-stored-sheets.sql drops the table.
-- barako:rerunnable

CREATE TABLE IF NOT EXISTS public.mt_doc_import_stored_sheets (
    tenant_id           varchar                     NOT NULL DEFAULT '*DEFAULT*',
    id                  uuid                        NOT NULL,
    data                jsonb                       NOT NULL,
    mt_last_modified    timestamp with time zone    NULL DEFAULT (transaction_timestamp()),
    mt_version          uuid                        NOT NULL DEFAULT (md5(random()::text || clock_timestamp()::text)::uuid),
    mt_dotnet_type      varchar                     NULL,
    CONSTRAINT pkey_mt_doc_import_stored_sheets_tenant_id_id PRIMARY KEY (tenant_id, id)
);

-- The sweep and a tenant's count read by ExpiresAt, and the per owner limit reads one owner's sheets
-- newest first. tenant_id comes last, as it does for the other per tenant indexes.
CREATE INDEX IF NOT EXISTS mt_doc_import_stored_sheets_idx_expires_at_tenant
    ON public.mt_doc_import_stored_sheets USING btree ((public.mt_immutable_timestamptz(data ->> 'ExpiresAt')), tenant_id);

CREATE INDEX IF NOT EXISTS mt_doc_import_stored_sheets_idx_owner_created_at_tenant
    ON public.mt_doc_import_stored_sheets USING btree ((CAST(data ->> 'OwnerUserId' as uuid)), (public.mt_immutable_timestamptz(data ->> 'CreatedAt')), tenant_id);

-- Row level security follows the database. Tenancy at the database is opt in (see
-- migrations/tenancy/001-app-role.sql), and this file is rerunnable, so db-migrate can run it on a
-- table that already exists. It must never take the tenant policy off a database that enforces
-- tenancy. Enforcement is read off the database: another table in public carries
-- marten_tenant_isolation. When one does, each table here gets the same policy, copied exactly, with
-- row level security enabled and forced when that table forces it, and a policy already there is
-- left alone. When none does, the policy is dropped and row level security turned off, which is
-- what db-assert expects from a host with Tenancy:DatabaseEnforcement off.

DO $policy$
DECLARE
    target constant text := 'mt_doc_import_stored_sheets';
    donor  record;
    forced boolean;
    roles  text;
BEGIN
    SELECT p.tablename, p.permissive, p.roles, p.cmd, p.qual, p.with_check
    INTO donor
    FROM pg_policies p
    WHERE p.schemaname = 'public'
      AND p.policyname = 'marten_tenant_isolation'
      AND p.tablename <> target
    ORDER BY p.tablename
    LIMIT 1;

    IF NOT FOUND THEN
        DROP POLICY IF EXISTS marten_tenant_isolation ON public.mt_doc_import_stored_sheets;
        ALTER TABLE public.mt_doc_import_stored_sheets NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE public.mt_doc_import_stored_sheets DISABLE ROW LEVEL SECURITY;
        RETURN;
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_policies p
        WHERE p.schemaname = 'public' AND p.tablename = target AND p.policyname = 'marten_tenant_isolation') THEN
        SELECT string_agg(CASE WHEN r = 'public' THEN 'PUBLIC' ELSE quote_ident(r) END, ', ')
        INTO roles
        FROM unnest(donor.roles) AS r;

        EXECUTE format('CREATE POLICY marten_tenant_isolation ON public.%I AS %s FOR %s TO %s%s%s',
            target,
            donor.permissive,
            donor.cmd,
            roles,
            CASE WHEN donor.qual IS NULL THEN '' ELSE format(' USING (%s)', donor.qual) END,
            CASE WHEN donor.with_check IS NULL THEN '' ELSE format(' WITH CHECK (%s)', donor.with_check) END);
        RAISE NOTICE 'tenant policy: put marten_tenant_isolation on public.%, copied from public.%', target, donor.tablename;
    END IF;

    SELECT c.relforcerowsecurity INTO forced
    FROM pg_class c
    JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE n.nspname = 'public' AND c.relname = donor.tablename;

    EXECUTE format('ALTER TABLE public.%I ENABLE ROW LEVEL SECURITY', target);
    IF forced THEN
        EXECUTE format('ALTER TABLE public.%I FORCE ROW LEVEL SECURITY', target);
    END IF;
END
$policy$;
