using System.Runtime.CompilerServices;
using barakoCMS.Models;
using Marten;
using Npgsql;

namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// The stored totals of plain public lists: published Public and Members entries counted per tenant,
/// type and sensitivity, kept by statement triggers in the transaction of each write. A total is the
/// sum of its rows. Each writer takes a row no other open transaction holds, so two writers never wait
/// for each other here. Only those triggers and the rebuild write the rows.
/// </summary>
/// <remarks>
/// The check at start cannot see what happens later: a trigger disabled or the table dropped while the
/// app runs, or entries written with triggers off (session_replication_role = replica, logical
/// replication, a restore of the content table alone with --disable-triggers).
/// barako_list_counts_rebuild() counts again from the entries.
/// </remarks>
internal static class ListTotals
{
    public const string Table = "barako_list_counts";

    private const string Policy = "marten_tenant_isolation";

    private const string Guard = "barako_list_counts_guard";

    private static readonly string[] Triggers =
    [
        "barako_list_counts_ins", "barako_list_counts_upd", "barako_list_counts_del", "barako_list_counts_trunc",
    ];

    private static readonly ConditionalWeakTable<IDocumentStore, object> Ready = new();

    /// <summary>Whether <see cref="CheckAsync"/> found the table and its triggers for this store.</summary>
    public static bool IsReady(IDocumentStore store) => Ready.TryGetValue(store, out _);

    /// <summary>The entries a total counts. Sensitive and Hidden entries are in no public list.</summary>
    private static string Listed =>
        $"list_status = {(int)ContentStatus.Published} AND list_sensitivity IN "
        + $"({(int)SensitivityLevel.Public}, {(int)SensitivityLevel.Members}) AND list_type IS NOT NULL";

    /// <summary>
    /// The table, the functions and the triggers, over the columns of <see cref="ListColumns"/>.
    /// migrations/6.0.0/content-list-counts.sql holds the same for public.
    /// </summary>
    /// <param name="schema">The document schema.</param>
    /// <param name="tenantSetting">The setting the tenant policy reads, or null with the tenant wall off.</param>
    public static string CreateSql(string schema, string? tenantSetting) =>
        TableSql(schema) + "\n" + SlotSql(schema) + "\n" + AddSql(schema) + "\n" + UpdateSql(schema) + "\n"
        + TruncateSql(schema) + "\n" + TriggerSql(schema) + "\n" + GuardSql(schema) + "\n" + RebuildSql(schema)
        + (tenantSetting is null ? "" : "\n" + PolicySql(schema, tenantSetting));

    public static string DropSql(string schema) => $"""
        {string.Join("\n", Triggers.Select(trigger => $"DROP TRIGGER IF EXISTS {trigger} ON {schema}.mt_doc_contents;"))}
        DROP TABLE IF EXISTS {schema}.{Table};
        DROP FUNCTION IF EXISTS {schema}.barako_list_counts_insert(), {schema}.barako_list_counts_update(),
            {schema}.barako_list_counts_delete(), {schema}.barako_list_counts_truncate(),
            {schema}.barako_list_counts_rebuild(), {schema}.barako_list_counts_slot(), {schema}.{Guard}();
        """;

    /// <summary>The tenant policy the content table has with the wall on, or its removal with the wall off.</summary>
    public static string PolicySql(string schema, string? tenantSetting)
    {
        var table = $"{schema}.{Table}";
        if (tenantSetting is null)
        {
            return $"""
                DROP POLICY IF EXISTS {Policy} ON {table};
                ALTER TABLE {table} NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE {table} DISABLE ROW LEVEL SECURITY;
                """;
        }

        var bound = $"tenant_id = (select current_setting('{tenantSetting.Replace("'", "''", StringComparison.Ordinal)}'))";
        return $"""
            ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {table} FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS {Policy} ON {table};
            CREATE POLICY {Policy} ON {table} USING ({bound}) WITH CHECK ({bound});
            """;
    }

    private static string TableSql(string schema) => $$"""
        CREATE TABLE IF NOT EXISTS {{schema}}.{{Table}} (
            tenant_id varchar NOT NULL,
            list_type text NOT NULL,
            list_sensitivity integer NOT NULL,
            slot integer NOT NULL,
            n bigint NOT NULL,
            PRIMARY KEY (tenant_id, list_type, list_sensitivity, slot)
        ) WITH (fillfactor = 50);
        """;

    /// <summary>Skips a row written by anything but the content triggers and the rebuild.</summary>
    private static string GuardSql(string schema) => $$"""
        -- A data-only restore loads the counts before the entries, whose triggers then count each again.
        -- The depth is 0 for a statement sent to this table and 1 for the content triggers' own.
        -- After the content table's triggers, so a rerun locks content first, as readers and writers do.
        CREATE OR REPLACE FUNCTION {{schema}}.{{Guard}}() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            RETURN NULL;
        END $$;
        DROP TRIGGER IF EXISTS {{Guard}} ON {{schema}}.{{Table}};
        CREATE TRIGGER {{Guard}} BEFORE INSERT OR UPDATE ON {{schema}}.{{Table}} FOR EACH ROW
            WHEN (pg_trigger_depth() = 0 AND current_setting('barako.list_count_rebuild', true) IS DISTINCT FROM 'on')
            EXECUTE FUNCTION {{schema}}.{{Guard}}();
        """;

    private static string SlotSql(string schema) => $$"""
        CREATE OR REPLACE FUNCTION {{schema}}.barako_list_counts_slot() RETURNS integer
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
        GRANT EXECUTE ON FUNCTION {{schema}}.barako_list_counts_slot() TO PUBLIC;
        """;

    /// <summary>The insert and delete trigger functions, which differ in the rows they read and the sign.</summary>
    private static string AddSql(string schema) =>
        AddSql(schema, "insert", "new_rows", "count(*)") + "\n" + AddSql(schema, "delete", "old_rows", "-count(*)");

    private static string AddSql(string schema, string name, string rows, string change) => $$"""
        CREATE OR REPLACE FUNCTION {{schema}}.barako_list_counts_{{name}}() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            INSERT INTO {{schema}}.{{Table}} AS c (tenant_id, list_type, list_sensitivity, slot, n)
            SELECT tenant_id, list_type, list_sensitivity, {{schema}}.barako_list_counts_slot(), {{change}}
            FROM {{rows}} WHERE {{Listed}}
            GROUP BY tenant_id, list_type, list_sensitivity ORDER BY 1, 2, 3
            ON CONFLICT (tenant_id, list_type, list_sensitivity, slot) DO UPDATE SET n = c.n + excluded.n;
            RETURN NULL;
        END $$;
        """;

    private static string UpdateSql(string schema) => $$"""
        CREATE OR REPLACE FUNCTION {{schema}}.barako_list_counts_update() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            INSERT INTO {{schema}}.{{Table}} AS c (tenant_id, list_type, list_sensitivity, slot, n)
            SELECT k.tenant_id, k.list_type, k.list_sensitivity, {{schema}}.barako_list_counts_slot(), sum(k.d)
            FROM (SELECT tenant_id, list_type, list_sensitivity, 1 AS d FROM new_rows WHERE {{Listed}}
                  UNION ALL
                  SELECT tenant_id, list_type, list_sensitivity, -1 FROM old_rows WHERE {{Listed}}) k
            GROUP BY k.tenant_id, k.list_type, k.list_sensitivity HAVING sum(k.d) <> 0 ORDER BY 1, 2, 3
            ON CONFLICT (tenant_id, list_type, list_sensitivity, slot) DO UPDATE SET n = c.n + excluded.n;
            RETURN NULL;
        END $$;
        """;

    private static string TruncateSql(string schema) => $$"""
        CREATE OR REPLACE FUNCTION {{schema}}.barako_list_counts_truncate() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            -- TRUNCATE and not DELETE: row security does not filter it, and truncate removes every tenant.
            TRUNCATE {{schema}}.{{Table}};
            RETURN NULL;
        END $$;
        """;

    /// <summary>Dropped and created, because CREATE OR REPLACE TRIGGER needs PostgreSQL 14.</summary>
    private static string TriggerSql(string schema)
    {
        var content = $"{schema}.mt_doc_contents";
        (string Name, string When, string Function)[] triggers =
        [
            (Triggers[0], "AFTER INSERT ON {0} REFERENCING NEW TABLE AS new_rows", "insert"),
            (Triggers[1], "AFTER UPDATE ON {0} REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows", "update"),
            (Triggers[2], "AFTER DELETE ON {0} REFERENCING OLD TABLE AS old_rows", "delete"),
            (Triggers[3], "AFTER TRUNCATE ON {0}", "truncate"),
        ];
        return string.Join("\n", triggers.Select(t =>
            $"DROP TRIGGER IF EXISTS {t.Name} ON {content};\n"
            + $"CREATE TRIGGER {t.Name} {t.When.Replace("{0}", content, StringComparison.Ordinal)}\n"
            + $"    FOR EACH STATEMENT EXECUTE FUNCTION {schema}.barako_list_counts_{t.Function}();"));
    }

    private static string RebuildSql(string schema) => $$"""
        CREATE OR REPLACE FUNCTION {{schema}}.barako_list_counts_rebuild() RETURNS void LANGUAGE plpgsql AS $$
        DECLARE
            content_forced boolean;
            counts_forced boolean;
        BEGIN
            IF current_setting('transaction_isolation') NOT IN ('read committed', 'read uncommitted') THEN
                RAISE EXCEPTION 'barako_list_counts_rebuild() needs read committed, to count what committed before its lock';
            END IF;
            SELECT relforcerowsecurity INTO content_forced FROM pg_class WHERE oid = '{{schema}}.mt_doc_contents'::regclass;
            SELECT relforcerowsecurity INTO counts_forced FROM pg_class WHERE oid = '{{schema}}.{{Table}}'::regclass;
            -- Content first, as readers and writers take it. Either lock stops writes and a second rebuild.
            IF content_forced THEN
                ALTER TABLE {{schema}}.mt_doc_contents NO FORCE ROW LEVEL SECURITY;
            ELSE
                LOCK TABLE {{schema}}.mt_doc_contents IN SHARE ROW EXCLUSIVE MODE;
            END IF;
            IF counts_forced THEN
                ALTER TABLE {{schema}}.{{Table}} NO FORCE ROW LEVEL SECURITY;
            END IF;
            -- A role the policy still binds would count one tenant or none and store that.
            IF row_security_active('{{schema}}.mt_doc_contents') OR row_security_active('{{schema}}.{{Table}}') THEN
                RAISE EXCEPTION 'barako_list_counts_rebuild() cannot see every tenant''s entries as role %. Run it as the owner of {{schema}}.mt_doc_contents. Nothing was changed.', current_user;
            END IF;
            DELETE FROM {{schema}}.{{Table}};
            -- The guard lets the rebuild's rows in by this, for this transaction and no longer.
            PERFORM set_config('barako.list_count_rebuild', 'on', true);
            INSERT INTO {{schema}}.{{Table}} (tenant_id, list_type, list_sensitivity, slot, n)
            SELECT tenant_id, list_type, list_sensitivity, 0, count(*)
            FROM {{schema}}.mt_doc_contents WHERE {{Listed}}
            GROUP BY tenant_id, list_type, list_sensitivity;
            PERFORM set_config('barako.list_count_rebuild', '', true);
            IF content_forced THEN
                ALTER TABLE {{schema}}.mt_doc_contents FORCE ROW LEVEL SECURITY;
            END IF;
            IF counts_forced THEN
                ALTER TABLE {{schema}}.{{Table}} FORCE ROW LEVEL SECURITY;
            END IF;
        END $$;
        """;

    /// <summary>
    /// Reads from the catalog, once the schema has been applied, whether the four content triggers and
    /// the guard are on and this role can use the table and the slot function. Without them a total is
    /// counted as before.
    /// </summary>
    public static async Task CheckAsync(IDocumentStore store, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        // One call for each privilege, because a list of them asks for any one.
        var usable = string.Join(" and ", new[] { "select", "insert", "update", "delete", "truncate" }
            .Select(right => $"coalesce(has_table_privilege(to_regclass(@counts), '{right}'), false)"));
        await using var command = new NpgsqlCommand(
            "select (select count(*) from pg_trigger where tgrelid = to_regclass(@content) "
            + "and tgname = any(@triggers) and tgenabled in ('O', 'A')) = @count "
            + "and exists (select 1 from pg_trigger where tgrelid = to_regclass(@counts) "
            + "and tgname = @guard and tgenabled in ('O', 'A')) "
            + $"and {usable} "
            + "and coalesce(has_function_privilege(to_regprocedure(@slot), 'execute'), false)",
            connection);
        command.Parameters.AddWithValue("content", SlugKey.TableName(schema));
        command.Parameters.AddWithValue("triggers", Triggers);
        command.Parameters.AddWithValue("count", Triggers.Length);
        command.Parameters.AddWithValue("counts", $"{schema}.{Table}");
        command.Parameters.AddWithValue("guard", Guard);
        command.Parameters.AddWithValue("slot", $"{schema}.barako_list_counts_slot()");

        if (await command.ExecuteScalarAsync(ct) is true)
        {
            Ready.AddOrUpdate(store, store);
        }
        else
        {
            Ready.Remove(store);
        }
    }
}
