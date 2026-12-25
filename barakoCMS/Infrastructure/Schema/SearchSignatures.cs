using System.Runtime.CompilerServices;
using barakoCMS.Core.Search;
using Marten;
using Npgsql;

namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// The tables of fast public search: one signature row per entry beside the content table, kept by
/// statement triggers in the transaction of each write. The triggers copy the list columns and the md5
/// of the search text. Only the application can compute a signature, so a new or changed entry is
/// unsigned until something signs it. Nothing makes these but the search-signatures command: there is
/// no migration file, and a new database starts without them.
/// </summary>
/// <remarks>
/// migrations/6.0.0/rollback-content-search.sql removes everything made here. The check at start cannot
/// see what happens later: a trigger disabled or a table dropped while the app runs, or entries written
/// with triggers off (logical replication, a restore with --disable-triggers).
/// barako_search_sigs_rebuild() brings the rows back in step with the entries.
/// </remarks>
internal static class SearchSignatures
{
    public const string Table = "barako_search_sigs";

    /// <summary>Holds the signature version once a fill has finished. No tenant owns it.</summary>
    public const string StateTable = "barako_search_state";

    public const string Index = "barako_search_sigs_idx_search";

    private static readonly string[] Functions =
    [
        "barako_search_sigs_upsert", "barako_search_sigs_delete",
        "barako_search_sigs_truncate", "barako_search_sigs_rebuild",
    ];

    private static readonly string[] Triggers =
    [
        "barako_search_sigs_ins", "barako_search_sigs_upd", "barako_search_sigs_del", "barako_search_sigs_trunc",
    ];

    private static readonly ConditionalWeakTable<IDocumentStore, object> Ready = new();

    /// <summary>Whether <see cref="CheckAsync"/> found everything in place for this store.</summary>
    public static bool IsReady(IDocumentStore store) => Ready.TryGetValue(store, out _);

    /// <summary>
    /// Everything the command installs, for one transaction run by the owner of the content table or a
    /// superuser. Safe to run again. It ends with a row for every entry, none of them signed here.
    /// </summary>
    public static string InstallSql(string schema) => string.Join("\n",
        LockSql(schema), TableSql(schema), FunctionSql(schema), RebuildSql(schema), TriggerSql(schema),
        OwnerSql(schema), PolicyCopySql(schema), $"SELECT {schema}.barako_search_sigs_rebuild();");

    /// <summary>
    /// Each object the command installs, and whether it is there: a trigger counts when it is enabled
    /// ALWAYS and the index when it is valid. A restore with --disable-triggers leaves a trigger enabled
    /// but not ALWAYS, after loading rows it did not see.
    /// </summary>
    public static async Task<List<(string Name, bool Present)>> InventoryAsync(
        NpgsqlConnection connection, string schema, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select 'table ' || t, to_regclass(@schema || '.' || t) is not null from unnest(@tables) as t "
            + "union all select 'index ' || @index, exists (select 1 from pg_index "
            + "where indexrelid = to_regclass(@schema || '.' || @index) and indisvalid) "
            + "union all select 'function ' || f, to_regprocedure(@schema || '.' || f || '()') is not null "
            + "from unnest(@functions) as f "
            + "union all select 'trigger ' || g, exists (select 1 from pg_trigger "
            + "where tgrelid = to_regclass(@content) and tgname = g and tgenabled = 'A') "
            + "from unnest(@triggers) as g",
            connection);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("tables", new[] { Table, StateTable });
        command.Parameters.AddWithValue("index", Index);
        command.Parameters.AddWithValue("functions", Functions);
        command.Parameters.AddWithValue("content", SlugKey.TableName(schema));
        command.Parameters.AddWithValue("triggers", Triggers);

        var objects = new List<(string, bool)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            objects.Add((reader.GetString(0), reader.GetBoolean(1)));
        }

        return objects;
    }

    /// <summary>
    /// Why the installed objects cannot be used, empty when they can, or null when none of them is
    /// there. <see cref="ListColumns.CheckAsync"/> has to have run for this store.
    /// </summary>
    public static async Task<IReadOnlyList<string>?> ProblemsAsync(IDocumentStore store, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        var objects = await InventoryAsync(connection, schema, ct);
        if (!objects.Any(o => o.Present))
        {
            return null;
        }

        var problems = objects.Where(o => !o.Present).Select(o => o.Name.StartsWith("trigger ", StringComparison.Ordinal)
            ? $"{o.Name} is missing or not enabled ALWAYS"
            : $"{o.Name} is missing, disabled or invalid").ToList();
        if (!ListColumns.IsReady(store))
        {
            problems.Add("the list columns are not ready, run db-migrate");
        }

        if (store.Options.Advanced.UseNGramSearchWithUnaccent)
        {
            problems.Add("Marten's unaccent ngram option is on, which signatures do not follow");
        }

        if (objects.Where(o => o.Name.StartsWith("table ", StringComparison.Ordinal)).All(o => o.Present))
        {
            problems.AddRange(await DataProblemsAsync(connection, schema, ct));
        }

        return problems;
    }

    /// <summary>Reads once the schema has been applied whether search may use the tables.</summary>
    public static async Task CheckAsync(IDocumentStore store, ILogger? logger, CancellationToken ct)
    {
        var problems = await ProblemsAsync(store, ct);
        if (problems is { Count: 0 })
        {
            Ready.AddOrUpdate(store, store);
            return;
        }

        Ready.Remove(store);
        if (problems is not null)
        {
            logger?.LogWarning(
                "Fast search is installed but not ready: {Reasons}. See search-signatures --status.",
                string.Join("; ", problems));
        }
    }

    /// <summary>The privileges a write and the fill need, then the row the finished fill writes.</summary>
    private static async Task<List<string>> DataProblemsAsync(
        NpgsqlConnection connection, string schema, CancellationToken ct)
    {
        var problems = new List<string>();
        await using (var privileges = new NpgsqlCommand(
            $"select right_ || ' on {Table}' from unnest(array['select','insert','update','delete','truncate']) as right_ "
            + "where not coalesce(has_table_privilege(to_regclass(@table), right_), false) "
            + $"union all select 'select on {StateTable}' "
            + "where not coalesce(has_table_privilege(to_regclass(@state), 'select'), false)",
            connection))
        {
            privileges.Parameters.AddWithValue("table", $"{schema}.{Table}");
            privileges.Parameters.AddWithValue("state", $"{schema}.{StateTable}");
            await using var reader = await privileges.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                problems.Add($"this role lacks {reader.GetString(0)}");
            }
        }

        if (problems.Count > 0)
        {
            return problems;
        }

        await using var state = new NpgsqlCommand(
            $"select exists (select 1 from {schema}.{StateTable} where version = @version)", connection);
        state.Parameters.AddWithValue("version", SearchSignature.Version);
        if (await state.ExecuteScalarAsync(ct) is not true)
        {
            problems.Add("the first fill has not finished");
        }

        return problems;
    }

    /// <summary>
    /// The first lock on the content table is the strongest the install needs, so an install running
    /// alone never upgrades it while others wait. Lifting forced row security and dropping a trigger
    /// that is there both need the strongest, which holds reads. A first install with the tenant wall
    /// off needs neither, so reads go on.
    /// </summary>
    private static string LockSql(string schema) => $$"""
        DO $lock$
        BEGIN
            IF (SELECT relforcerowsecurity FROM pg_class WHERE oid = '{{schema}}.mt_doc_contents'::regclass)
                OR EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = '{{schema}}.mt_doc_contents'::regclass
                    AND tgname IN ('{{string.Join("', '", Triggers)}}')) THEN
                LOCK TABLE {{schema}}.mt_doc_contents IN ACCESS EXCLUSIVE MODE;
            ELSE
                LOCK TABLE {{schema}}.mt_doc_contents IN SHARE ROW EXCLUSIVE MODE;
            END IF;
        END $lock$;
        """;

    /// <summary>
    /// The signature is kept in its row, never compressed or moved aside, so the index can carry it.
    /// The state row goes, because a new or mended install has not been filled yet.
    /// </summary>
    private static string TableSql(string schema) => $$"""
        CREATE TABLE IF NOT EXISTS {{schema}}.{{Table}} (
            tenant_id varchar NOT NULL,
            id uuid NOT NULL,
            list_type text,
            list_status integer,
            list_sensitivity integer,
            list_created timestamp,
            text_md5 uuid,
            sig_md5 uuid,
            sig_version smallint,
            sig bit({{SearchSignature.Bits}}),
            PRIMARY KEY (tenant_id, id)
        );
        ALTER TABLE {{schema}}.{{Table}} ALTER COLUMN sig SET STORAGE PLAIN;
        DO $index$
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_index WHERE indexrelid = to_regclass('{{schema}}.{{Index}}') AND NOT indisvalid) THEN
                DROP INDEX {{schema}}.{{Index}};
            END IF;
        END $index$;
        CREATE INDEX IF NOT EXISTS {{Index}} ON {{schema}}.{{Table}}
            (tenant_id, list_type, list_status, list_created DESC, id)
            INCLUDE (list_sensitivity, text_md5, sig_md5, sig_version, sig);
        CREATE TABLE IF NOT EXISTS {{schema}}.{{StateTable}} (version smallint PRIMARY KEY);
        DELETE FROM {{schema}}.{{StateTable}};
        """;

    /// <summary>
    /// One row per entry, in key order so two writers lock rows the same way round. A write that changes
    /// none of the copied values leaves the row alone, so it keeps its signature.
    /// </summary>
    private static string UpsertSql(string schema, string rows) => $"""
        INSERT INTO {schema}.{Table} AS s
            (tenant_id, id, list_type, list_status, list_sensitivity, list_created, text_md5)
        SELECT tenant_id, id, list_type, list_status, list_sensitivity, list_created, md5(data ->> 'SearchText')::uuid
        FROM {rows} ORDER BY tenant_id, id
        ON CONFLICT (tenant_id, id) DO UPDATE SET list_type = excluded.list_type,
            list_status = excluded.list_status, list_sensitivity = excluded.list_sensitivity,
            list_created = excluded.list_created, text_md5 = excluded.text_md5
        WHERE (s.list_type, s.list_status, s.list_sensitivity, s.list_created, s.text_md5) IS DISTINCT FROM
            (excluded.list_type, excluded.list_status, excluded.list_sensitivity, excluded.list_created, excluded.text_md5);
        """;

    private static string FunctionSql(string schema) => $$"""
        CREATE OR REPLACE FUNCTION {{schema}}.barako_search_sigs_upsert() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            {{UpsertSql(schema, "new_rows")}}
            RETURN NULL;
        END $$;
        CREATE OR REPLACE FUNCTION {{schema}}.barako_search_sigs_delete() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            DELETE FROM {{schema}}.{{Table}} s USING old_rows o WHERE s.tenant_id = o.tenant_id AND s.id = o.id;
            RETURN NULL;
        END $$;
        CREATE OR REPLACE FUNCTION {{schema}}.barako_search_sigs_truncate() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            -- TRUNCATE and not DELETE: row security does not filter it, and truncate removes every tenant.
            TRUNCATE {{schema}}.{{Table}};
            RETURN NULL;
        END $$;
        """;

    private static string RebuildSql(string schema) => $$"""
        CREATE OR REPLACE FUNCTION {{schema}}.barako_search_sigs_rebuild() RETURNS void LANGUAGE plpgsql AS $$
        DECLARE
            content_forced boolean;
            sigs_forced boolean;
        BEGIN
            IF current_setting('transaction_isolation') NOT IN ('read committed', 'read uncommitted') THEN
                RAISE EXCEPTION 'barako_search_sigs_rebuild() needs read committed, to see what committed before its lock';
            END IF;
            SELECT relforcerowsecurity INTO content_forced FROM pg_class WHERE oid = '{{schema}}.mt_doc_contents'::regclass;
            SELECT relforcerowsecurity INTO sigs_forced FROM pg_class WHERE oid = '{{schema}}.{{Table}}'::regclass;
            -- Content first, as writers take it. Either lock stops writes and a second rebuild.
            IF content_forced THEN
                ALTER TABLE {{schema}}.mt_doc_contents NO FORCE ROW LEVEL SECURITY;
            ELSE
                LOCK TABLE {{schema}}.mt_doc_contents IN SHARE ROW EXCLUSIVE MODE;
            END IF;
            IF sigs_forced THEN
                ALTER TABLE {{schema}}.{{Table}} NO FORCE ROW LEVEL SECURITY;
            END IF;
            -- A role the policy still binds would see one tenant or none and drop the others' rows.
            IF row_security_active('{{schema}}.mt_doc_contents') OR row_security_active('{{schema}}.{{Table}}') THEN
                RAISE EXCEPTION 'barako_search_sigs_rebuild() cannot see every tenant''s entries as role %. Run it as the owner of {{schema}}.mt_doc_contents. Nothing was changed.', current_user;
            END IF;
            DELETE FROM {{schema}}.{{Table}} s WHERE NOT EXISTS (
                SELECT 1 FROM {{schema}}.mt_doc_contents c WHERE c.tenant_id = s.tenant_id AND c.id = s.id);
            {{UpsertSql(schema, $"{schema}.mt_doc_contents")}}
            IF content_forced THEN
                ALTER TABLE {{schema}}.mt_doc_contents FORCE ROW LEVEL SECURITY;
            END IF;
            IF sigs_forced THEN
                ALTER TABLE {{schema}}.{{Table}} FORCE ROW LEVEL SECURITY;
            END IF;
        END $$;
        """;

    /// <summary>
    /// Dropped and created, because CREATE OR REPLACE TRIGGER needs PostgreSQL 14. Enabled always, so
    /// a session in the replica role keeps the rows too.
    /// </summary>
    private static string TriggerSql(string schema)
    {
        var content = $"{schema}.mt_doc_contents";
        (string Name, string When, string Function)[] triggers =
        [
            (Triggers[0], "AFTER INSERT ON {0} REFERENCING NEW TABLE AS new_rows", "upsert"),
            (Triggers[1], "AFTER UPDATE ON {0} REFERENCING NEW TABLE AS new_rows", "upsert"),
            (Triggers[2], "AFTER DELETE ON {0} REFERENCING OLD TABLE AS old_rows", "delete"),
            (Triggers[3], "AFTER TRUNCATE ON {0}", "truncate"),
        ];
        return string.Join("\n", triggers.Select(t =>
            $"DROP TRIGGER IF EXISTS {t.Name} ON {content};\n"
            + $"CREATE TRIGGER {t.Name} {t.When.Replace("{0}", content, StringComparison.Ordinal)}\n"
            + $"    FOR EACH STATEMENT EXECUTE FUNCTION {schema}.barako_search_sigs_{t.Function}();\n"
            + $"ALTER TABLE {content} ENABLE ALWAYS TRIGGER {t.Name};"));
    }

    /// <summary>A superuser may run the install, and the application role owns the content table.</summary>
    private static string OwnerSql(string schema) => $$"""
        DO $owner$
        DECLARE
            content_owner name;
            relation text;
            routine regprocedure;
        BEGIN
            SELECT pg_get_userbyid(relowner) INTO content_owner FROM pg_class WHERE oid = '{{schema}}.mt_doc_contents'::regclass;
            FOREACH relation IN ARRAY ARRAY['{{schema}}.{{Table}}', '{{schema}}.{{StateTable}}'] LOOP
                IF (SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = relation::regclass) <> content_owner THEN
                    EXECUTE format('ALTER TABLE %s OWNER TO %I', relation, content_owner);
                END IF;
            END LOOP;
            FOR routine IN SELECT oid::regprocedure FROM pg_proc
                WHERE pronamespace = '{{schema}}'::regnamespace AND proname LIKE 'barako\_search\_sigs\_%'
                    AND pg_get_userbyid(proowner) <> content_owner
            LOOP
                EXECUTE format('ALTER FUNCTION %s OWNER TO %I', routine, content_owner);
            END LOOP;
        END $owner$;
        """;

    /// <summary>The content table's tenant policy, or none when it has none.</summary>
    private static string PolicyCopySql(string schema) => $$"""
        DO $policy$
        DECLARE donor record;
        BEGIN
            SELECT p.permissive, p.roles, p.cmd, p.qual, p.with_check, c.relforcerowsecurity
            INTO donor FROM pg_policies p
            JOIN pg_class c ON c.oid = '{{schema}}.mt_doc_contents'::regclass
            WHERE p.schemaname = '{{schema}}' AND p.tablename = 'mt_doc_contents' AND p.policyname = '{{TenantPolicy.Name}}';
            IF NOT FOUND THEN
                {{TenantPolicy.Sql($"{schema}.{Table}", null)}}
            ELSE
                DROP POLICY IF EXISTS {{TenantPolicy.Name}} ON {{schema}}.{{Table}};
                EXECUTE format('CREATE POLICY {{TenantPolicy.Name}} ON {{schema}}.{{Table}} AS %s FOR %s TO %s USING (%s) WITH CHECK (%s)',
                    donor.permissive, donor.cmd,
                    (SELECT string_agg(CASE WHEN r = 'public' THEN 'PUBLIC' ELSE quote_ident(r) END, ', ') FROM unnest(donor.roles) AS r),
                    donor.qual, coalesce(donor.with_check, donor.qual));
                ALTER TABLE {{schema}}.{{Table}} ENABLE ROW LEVEL SECURITY;
                IF donor.relforcerowsecurity THEN
                    ALTER TABLE {{schema}}.{{Table}} FORCE ROW LEVEL SECURITY;
                END IF;
            END IF;
        END $policy$;
        """;
}
