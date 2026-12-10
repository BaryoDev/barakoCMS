-- Undoes db-partition webhook-deliveries: puts the webhook delivery table back as one ordinary table.
--
-- There is no forward file for this. The move is a command an operator chooses to run
-- (docs/migrations.md, "Partitioning the webhook delivery table"), so db-migrate never moves a
-- database by itself. This file is the way back, and it does nothing on a database that was never moved.
--
-- Run it with the API stopped, as every rollback is run, and with Webhooks__Partitioning__Enabled
-- turned off before the API starts again, so the build declares the table the way this leaves it:
--
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 --single-transaction -f migrations/6.0.0/rollback-webhook-deliveries-partition.sql
--
-- WHAT IT DOES. When the table the move kept, mt_doc_webhook_deliveries_pre622, is still there, it
-- is made equal to the partitioned table (rows written since the move are added, rows deleted
-- since are removed, changed rows are overwritten), the partitioned table and its partitions are
-- dropped, and the kept table takes the name and the index names it had. When the kept table was
-- dropped, a new ordinary table is built, every row is copied into it, and the partitioned table is
-- dropped: that takes as long as the move's copy did.
--
-- WHAT IS LOST. The created_at column, which only the partitioned table has, and the partitions.
-- The tenant policy is kept: the table that comes back gets the partitioned table's policy, and is
-- forced when either table was, so turning enforcement on after the move does not leave it bare.
--
-- Safe to run twice: the second run finds no partitioned table and says so.
-- barako:rerunnable

DO $rollback$
DECLARE
    parent_oid     regclass := to_regclass('public.mt_doc_webhook_deliveries');
    kept_oid       regclass := to_regclass('public.mt_doc_webhook_deliveries_pre622');
    parent_enabled boolean;
    parent_forced  boolean;
    kept_forced    boolean := false;
    using_expr     text;
    check_expr     text;
    r              record;
BEGIN
    IF parent_oid IS NULL OR (SELECT c.relkind FROM pg_class c WHERE c.oid = parent_oid) <> 'p' THEN
        RAISE NOTICE 'public.mt_doc_webhook_deliveries is not a partitioned table. Nothing to roll back.';
        RETURN;
    END IF;

    -- The tenant policy the partitioned table carries, read before it is dropped.
    SELECT c.relrowsecurity, c.relforcerowsecurity INTO parent_enabled, parent_forced
    FROM pg_class c WHERE c.oid = parent_oid;
    SELECT pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid)
    INTO using_expr, check_expr
    FROM pg_policy p WHERE p.polrelid = parent_oid AND p.polname = 'marten_tenant_isolation';

    -- This file runs as the table's owner, and a forced policy binds the owner to a tenant. The
    -- transaction needs every tenant's rows, so the policy is lifted for it and put back below.
    LOCK TABLE public.mt_doc_webhook_deliveries IN ACCESS EXCLUSIVE MODE;
    IF parent_forced THEN
        ALTER TABLE public.mt_doc_webhook_deliveries NO FORCE ROW LEVEL SECURITY;
    END IF;

    IF kept_oid IS NOT NULL THEN
        LOCK TABLE public.mt_doc_webhook_deliveries_pre622 IN ACCESS EXCLUSIVE MODE;
        SELECT c.relforcerowsecurity INTO kept_forced FROM pg_class c WHERE c.oid = kept_oid;
        IF kept_forced THEN
            ALTER TABLE public.mt_doc_webhook_deliveries_pre622 NO FORCE ROW LEVEL SECURITY;
        END IF;

        DELETE FROM public.mt_doc_webhook_deliveries_pre622 k
        WHERE NOT EXISTS (
            SELECT 1 FROM public.mt_doc_webhook_deliveries m WHERE m.tenant_id = k.tenant_id AND m.id = k.id);

        INSERT INTO public.mt_doc_webhook_deliveries_pre622
            (tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type)
        SELECT tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type
        FROM public.mt_doc_webhook_deliveries
        ON CONFLICT (tenant_id, id) DO UPDATE
            SET data = EXCLUDED.data,
                mt_last_modified = EXCLUDED.mt_last_modified,
                mt_version = EXCLUDED.mt_version,
                mt_dotnet_type = EXCLUDED.mt_dotnet_type;

        DROP TABLE public.mt_doc_webhook_deliveries;
        ALTER TABLE public.mt_doc_webhook_deliveries_pre622 RENAME TO mt_doc_webhook_deliveries;

        FOR r IN
            SELECT c.relname
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            WHERE i.indrelid = 'public.mt_doc_webhook_deliveries'::regclass
              AND c.relname LIKE 'mt\_doc\_webhook\_deliveries\_pre622\_%'
              AND NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conindid = i.indexrelid)
        LOOP
            EXECUTE format('ALTER INDEX public.%I RENAME TO %I', r.relname, replace(r.relname, '_pre622', ''));
        END LOOP;

        -- Enforcement may have been turned on after the move, so the kept table can lack what the
        -- partitioned table has. The partitioned table's policy wins.
        IF parent_enabled AND using_expr IS NOT NULL THEN
            ALTER TABLE public.mt_doc_webhook_deliveries ENABLE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS marten_tenant_isolation ON public.mt_doc_webhook_deliveries;
            EXECUTE format(
                'CREATE POLICY marten_tenant_isolation ON public.mt_doc_webhook_deliveries USING (%s) WITH CHECK (%s)',
                using_expr, check_expr);
        END IF;
        IF kept_forced OR parent_forced THEN
            ALTER TABLE public.mt_doc_webhook_deliveries FORCE ROW LEVEL SECURITY;
        END IF;
    ELSE
        -- The same columns and key as migrations/4.0.0/3.x-to-4.0.sql, without created_at.
        CREATE TABLE public.mt_doc_webhook_deliveries_restore (
            id               uuid                        NOT NULL,
            data             jsonb                       NOT NULL,
            mt_last_modified timestamp with time zone    NULL DEFAULT (transaction_timestamp()),
            mt_version       uuid                        NOT NULL DEFAULT (md5(random()::text || clock_timestamp()::text)::uuid),
            mt_dotnet_type   varchar                     NULL,
            tenant_id        varchar                     NOT NULL DEFAULT '*DEFAULT*',
            CONSTRAINT pkey_mt_doc_webhook_deliveries_tenant_id_id PRIMARY KEY (tenant_id, id)
        );

        INSERT INTO public.mt_doc_webhook_deliveries_restore
            (tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type)
        SELECT tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type
        FROM public.mt_doc_webhook_deliveries;

        DROP TABLE public.mt_doc_webhook_deliveries;
        ALTER TABLE public.mt_doc_webhook_deliveries_restore RENAME TO mt_doc_webhook_deliveries;

        CREATE INDEX mt_doc_webhook_deliveries_idx_workflow_id
            ON public.mt_doc_webhook_deliveries USING btree ((CAST(data ->> 'WorkflowId' as uuid)));
        CREATE INDEX mt_doc_webhook_deliveries_idx_created_at
            ON public.mt_doc_webhook_deliveries USING btree ((public.mt_immutable_timestamptz(data ->> 'CreatedAt')));

        IF parent_enabled AND using_expr IS NOT NULL THEN
            ALTER TABLE public.mt_doc_webhook_deliveries ENABLE ROW LEVEL SECURITY;
            EXECUTE format(
                'CREATE POLICY marten_tenant_isolation ON public.mt_doc_webhook_deliveries USING (%s) WITH CHECK (%s)',
                using_expr, check_expr);
            IF parent_forced THEN
                ALTER TABLE public.mt_doc_webhook_deliveries FORCE ROW LEVEL SECURITY;
            END IF;
        END IF;
    END IF;
END
$rollback$;
