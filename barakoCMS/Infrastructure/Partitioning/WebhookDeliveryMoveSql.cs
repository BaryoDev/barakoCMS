namespace barakoCMS.Infrastructure.Partitioning;

/// <summary>
/// The statements <see cref="WebhookDeliveryMove"/> runs. Every name in them is a constant here. A
/// tenant reaches a statement only as a parameter, and a date only as a <see cref="DateOnly"/> that
/// <see cref="WebhookDeliveryPartitioning"/> formats.
/// </summary>
internal static class WebhookDeliveryMoveSql
{
    public const string Old = "public.mt_doc_webhook_deliveries";

    /// <summary>The partitioned copy while it is built. The swap takes the suffix off.</summary>
    public const string StageName = "mt_doc_webhook_deliveries_p622";

    public const string Stage = "public." + StageName;

    /// <summary>The copy's DEFAULT partition, named from the copy the way Marten names the real one.</summary>
    public const string StageDefault = Stage + "_default";

    public const string Kept = "public." + WebhookDeliveryPartitioning.KeptTableName;

    public const string Deletes = "public.mt_webhook_deliveries_move_deletes";
    public const string Progress = "public.mt_webhook_deliveries_move_progress";
    public const string Marker = "public.mt_webhook_deliveries_move_marker";
    public const string CopyFunction = "public.mt_webhook_deliveries_move_copy";
    public const string TriggerName = "mt_webhook_deliveries_move";

    public const string BackfillComplete = "backfill-complete";

    /// <summary>The session setting Marten's tenant policy compares <c>tenant_id</c> with.</summary>
    public const string TenantSetting = "app.tenant_id";

    /// <summary>The columns of the old table, in name order. The copy names every one of them.</summary>
    public static readonly string[] OldColumns =
        ["data", "id", "mt_dotnet_type", "mt_last_modified", "mt_version", "tenant_id"];

    /// <summary>The columns of the partitioned table: the old ones and the day it is partitioned on.</summary>
    public static readonly string[] StageColumns = [.. OldColumns, "created_at"];

    private const string ColumnList = "tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type, created_at";

    /// <summary>The state of the database, in one round trip.</summary>
    public const string Probe =
        $"""
        select current_setting('server_version_num')::int,
               (select c.relkind::text from pg_class c where c.oid = to_regclass('{Old}')),
               (select c.relkind::text from pg_class c where c.oid = to_regclass('{Stage}')),
               to_regclass('{Kept}') is not null,
               to_regclass('{Progress}') is not null,
               exists (select 1 from pg_trigger t
                       where t.tgrelid = to_regclass('{Old}') and t.tgname = '{TriggerName}' and not t.tgisinternal)
        """;

    public const string ColumnsOf =
        "select column_name from information_schema.columns "
        + "where table_schema = 'public' and table_name = @name order by column_name";

    public const string CreateHelperTables =
        $"""
        create table if not exists {Deletes} (
            tenant_id varchar not null,
            id uuid not null,
            primary key (tenant_id, id));
        create table if not exists {Progress} (
            tenant_id varchar primary key,
            last_id uuid null,
            done boolean not null default false);
        create table if not exists {Marker} (
            name text primary key,
            at timestamptz not null default now());
        """;

    /// <summary>
    /// The day a row is partitioned on, as the application stores it. The application writes the
    /// column from a <see cref="DateTimeOffset"/> through Npgsql, which cuts the 100 nanosecond ticks
    /// to microseconds. Postgres rounds when it reads the seventh digit from text, and a row whose
    /// column differs from that is a different row to the application's next Store, so the digit is
    /// cut here first. A row with no CreatedAt falls back to the time it was last modified.
    /// </summary>
    public static string CreatedAt(string row) =>
        $"coalesce((regexp_replace({row}.data ->> 'CreatedAt', '(\\.[0-9]{{6}})[0-9]+', '\\1'))::timestamptz, {row}.mt_last_modified)";

    /// <summary>
    /// What the old table's writers also do to the copy, for as long as the trigger exists. An insert
    /// or update lands in the copy and clears a delete noted earlier for the same row. A delete leaves
    /// the copy and is noted, so that a batch which read the row before it went cannot bring it back.
    /// </summary>
    public static readonly string CopyFunctionBody =
        $"""
        create or replace function {CopyFunction}() returns trigger
        language plpgsql
        as $fn$
        begin
            if tg_op = 'DELETE' then
                delete from {Stage} where tenant_id = old.tenant_id and id = old.id;
                insert into {Deletes} (tenant_id, id) values (old.tenant_id, old.id) on conflict do nothing;
                return old;
            end if;

            delete from {Deletes} where tenant_id = new.tenant_id and id = new.id;
            insert into {Stage} ({ColumnList})
            values (new.tenant_id, new.id, new.data, new.mt_last_modified, new.mt_version, new.mt_dotnet_type,
                    {CreatedAt("new")})
            on conflict (tenant_id, id, created_at) do update
                set data = excluded.data,
                    mt_last_modified = excluded.mt_last_modified,
                    mt_version = excluded.mt_version,
                    mt_dotnet_type = excluded.mt_dotnet_type;
            return new;
        end
        $fn$
        """;

    public const string CreateTrigger =
        $"""
        create trigger {TriggerName}
        after insert or update or delete on {Old}
        for each row execute function {CopyFunction}()
        """;

    /// <summary>
    /// One batch of one tenant's rows after a given id, written to the copy. A row the trigger
    /// already wrote is newer than this read of it and stays.
    /// </summary>
    public static readonly string CopyBatch =
        $"""
        with batch as (
            select tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type
            from {Old}
            where tenant_id = @tenant and (@after::uuid is null or id > @after::uuid)
            order by id
            limit @size
        ), copied as (
            insert into {Stage} ({ColumnList})
            select tenant_id, id, data, mt_last_modified, mt_version, mt_dotnet_type, {CreatedAt("batch")}
            from batch
            on conflict (tenant_id, id, created_at) do nothing
            returning 1
        )
        select (select count(*) from batch)::int, (select id from batch order by id desc limit 1)
        """;

    public const string SetTenant = $"select set_config('{TenantSetting}', @tenant, false)";

    public const string ReadProgress = $"select last_id, done from {Progress} where tenant_id = @tenant";

    public const string WriteProgress =
        $"""
        insert into {Progress} (tenant_id, last_id, done) values (@tenant, @last, @done)
        on conflict (tenant_id) do update set last_id = excluded.last_id, done = excluded.done
        """;

    public const string HasMarker = $"select exists (select 1 from {Marker} where name = @name)";

    public const string WriteMarker = $"insert into {Marker} (name) values (@name) on conflict do nothing";

    /// <summary>The newest and oldest day on the old table, read from the index the table already has.</summary>
    public const string CreatedAtRange =
        "select min(public.mt_immutable_timestamptz(data ->> 'CreatedAt')), "
        + $"max(public.mt_immutable_timestamptz(data ->> 'CreatedAt')) from {Old}";

    public const string CreatedAtRangeOfTenant =
        "select min(public.mt_immutable_timestamptz(data ->> 'CreatedAt')), "
        + $"max(public.mt_immutable_timestamptz(data ->> 'CreatedAt')) from {Old} where tenant_id = @tenant";

    public const string DistinctTenants = $"select distinct tenant_id from {Old}";

    public const string ApplyDeletes =
        $"delete from {Stage} s using {Deletes} d where s.tenant_id = d.tenant_id and s.id = d.id";

    public const string RowLevelSecurityForced =
        $"select c.relforcerowsecurity from pg_class c where c.oid = '{Old}'::regclass";

    /// <summary>The unpartitioned table's indexes that are not behind a constraint get a name of their own, so the new table can have the usual ones.</summary>
    public const string RenameOldIndexes =
        $$"""
        do $do$
        declare r record;
        begin
            for r in
                select c.relname
                from pg_index i
                join pg_class c on c.oid = i.indexrelid
                where i.indrelid = '{{Kept}}'::regclass
                  and c.relname like 'mt\_doc\_webhook\_deliveries\_%'
                  and not exists (select 1 from pg_constraint k where k.conindid = i.indexrelid)
            loop
                execute format('alter index public.%I rename to %I', r.relname,
                    replace(r.relname, '{{WebhookDeliveryPartitioning.TableName}}', '{{WebhookDeliveryPartitioning.KeptTableName}}'));
            end loop;
        end
        $do$
        """;

    /// <summary>The copy takes the names Marten declares: the partitions' indexes, the partitions, the parent's indexes, its key, then the parent.</summary>
    public const string RenameStage =
        $$"""
        do $do$
        declare r record;
        begin
            -- An index made for a partition is named from the partition and is not renamed with it.
            -- Renaming one that backs a key renames the key too.
            for r in
                select c.relname
                from pg_inherits i
                join pg_index x on x.indrelid = i.inhrelid
                join pg_class c on c.oid = x.indexrelid
                where i.inhparent = '{{Stage}}'::regclass
            loop
                execute format('alter index public.%I rename to %I', r.relname, replace(r.relname, '_p622', ''));
            end loop;

            for r in
                select c.relname
                from pg_inherits i
                join pg_class c on c.oid = i.inhrelid
                where i.inhparent = '{{Stage}}'::regclass
            loop
                execute format('alter table public.%I rename to %I', r.relname, replace(r.relname, '_p622', ''));
            end loop;

            for r in
                select c.relname
                from pg_index i
                join pg_class c on c.oid = i.indexrelid
                where i.indrelid = '{{Stage}}'::regclass
                  and not exists (select 1 from pg_constraint k where k.conindid = i.indexrelid)
            loop
                execute format('alter index public.%I rename to %I', r.relname, replace(r.relname, '_p622', ''));
            end loop;

            for r in
                select k.conname
                from pg_constraint k
                where k.conrelid = '{{Stage}}'::regclass and k.contype = 'p'
            loop
                execute format('alter table {{Stage}} rename constraint %I to %I', r.conname, replace(r.conname, '_p622', ''));
            end loop;

            alter table {{Stage}} rename to {{WebhookDeliveryPartitioning.TableName}};
        end
        $do$
        """;

    public const string DropHelpers =
        $"""
        drop trigger {TriggerName} on {Kept};
        drop function {CopyFunction}();
        drop table {Deletes}, {Progress}, {Marker};
        """;

    public const string DropAll =
        $"""
        drop trigger if exists {TriggerName} on {Old};
        drop function if exists {CopyFunction}();
        drop table if exists {Stage};
        drop table if exists {Deletes}, {Progress}, {Marker};
        """;
}
