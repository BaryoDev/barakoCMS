using System.Runtime.CompilerServices;
using Marten;
using Npgsql;

namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// The columns a plain public list is read by, and with the tenant wall on other public lists are
/// narrowed by: generated copies of an entry's type, status, sensitivity and creation time, and one
/// index over them, so a plain page and its total come from the index.
/// </summary>
/// <remarks>
/// Plain columns and not expression indexes because of row level security: with it on, only a leakproof
/// operator can be an index condition, and the jsonb operators are not leakproof.
/// </remarks>
internal static class ListColumns
{
    public const string Index = "mt_doc_contents_idx_list";

    private static readonly string[] Columns = ["list_type", "list_status", "list_sensitivity", "list_created"];

    private static readonly ConditionalWeakTable<IDocumentStore, object> Ready = new();

    /// <summary>Whether <see cref="CheckAsync"/> found the columns and their index for this store.</summary>
    public static bool IsReady(IDocumentStore store) => Ready.TryGetValue(store, out _);

    /// <summary>The columns and the index, named as Marten names what it did not declare.</summary>
    public static IEnumerable<string> Extras() => Columns.Select(column => $"column {column}").Append($"index {Index}");

    /// <summary>
    /// The function, the columns and the index. migrations/6.0.0/content-list-columns.sql holds the same
    /// for public. The function is what Marten's mt_immutable_timestamp does, declared here because a new
    /// content table is created before Marten creates that one.
    /// </summary>
    public static string CreateSql(string schema) => $$"""
        CREATE OR REPLACE FUNCTION {{schema}}.barako_list_created(value text) RETURNS timestamp
            LANGUAGE sql IMMUTABLE PARALLEL SAFE
            AS $$ SELECT value::timestamp $$;
        GRANT EXECUTE ON FUNCTION {{schema}}.barako_list_created(text) TO PUBLIC;
        ALTER TABLE {{schema}}.mt_doc_contents
            ADD COLUMN IF NOT EXISTS list_type text GENERATED ALWAYS AS (data ->> 'ContentType') STORED,
            ADD COLUMN IF NOT EXISTS list_status integer GENERATED ALWAYS AS (CAST(data ->> 'Status' AS integer)) STORED,
            ADD COLUMN IF NOT EXISTS list_sensitivity integer GENERATED ALWAYS AS (
                CASE WHEN data ->> 'Sensitivity' ~ '^[0-9]{1,9}$' THEN CAST(data ->> 'Sensitivity' AS integer) END) STORED,
            ADD COLUMN IF NOT EXISTS list_created timestamp GENERATED ALWAYS AS ({{schema}}.barako_list_created(data ->> 'CreatedAt')) STORED;
        CREATE INDEX IF NOT EXISTS {{Index}} ON {{schema}}.mt_doc_contents
            (tenant_id, list_type, list_status, list_created DESC, id) INCLUDE (list_sensitivity);
        """;

    public static string DropSql(string schema) => $"""
        DROP INDEX IF EXISTS {schema}.{Index};
        ALTER TABLE IF EXISTS {schema}.mt_doc_contents
            {string.Join(", ", Columns.Select(column => $"DROP COLUMN IF EXISTS {column}"))};
        DROP FUNCTION IF EXISTS {schema}.barako_list_created(text);
        """;

    /// <summary>
    /// Reads from the catalog, once the schema has been applied, whether this database has all four
    /// columns and a valid index and lets this role call the function. Without them a list stays as it was.
    /// </summary>
    public static async Task CheckAsync(IDocumentStore store, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "select (select count(*) from pg_attribute where attrelid = to_regclass(@table) "
            + "and attname = any(@columns) and attgenerated = 's' and not attisdropped) = @count "
            + "and coalesce((select indisvalid from pg_index where indexrelid = to_regclass(@index)), false) "
            + "and coalesce(has_function_privilege(to_regprocedure(@function), 'execute'), false)",
            connection);
        command.Parameters.AddWithValue("table", SlugKey.TableName(schema));
        command.Parameters.AddWithValue("columns", Columns);
        command.Parameters.AddWithValue("count", Columns.Length);
        command.Parameters.AddWithValue("index", $"{schema}.{Index}");
        command.Parameters.AddWithValue("function", $"{schema}.barako_list_created(text)");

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
