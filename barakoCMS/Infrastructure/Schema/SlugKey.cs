using System.Runtime.CompilerServices;
using Marten;
using Npgsql;
using Weasel.Postgresql.Tables;

namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// The indexed slug key on the content table: a generated column over the entry's own type and slug,
/// which lets a lookup by slug read one index entry instead of every entry of the type.
/// </summary>
/// <remarks>
/// The column only narrows. The caller keeps its own predicate in the same WHERE, and both sides of
/// the key are computed by <c>barako_slug_key</c> in the database, so neither side lower cases in C#.
/// The key holds the first 200 characters of each part, so no value is too long for the index.
/// </remarks>
internal static class SlugKey
{
    private const string ContentTable = "mt_doc_contents";
    private const string Column = "slug_key";
    public const string Index = "mt_doc_contents_idx_slug_key";

    private static readonly ConditionalWeakTable<IDocumentStore, object> Ready = new();

    /// <summary>Whether <see cref="CheckAsync"/> found the column and its index for this store.</summary>
    public static bool IsReady(IDocumentStore store) => Ready.TryGetValue(store, out _);

    /// <summary>The condition a lookup adds beside its own: the parameters are the content type and the slug.</summary>
    public static string Condition(IDocumentStore store) =>
        $"d.{Column} = {store.Options.DatabaseSchemaName}.barako_slug_key(?, ?)";

    public static string IndexName(string schema) => $"{schema}.{Index}";

    public static string TableName(string schema) => $"{schema}.{ContentTable}";

    /// <summary>The functions, the column and the index. migrations/6.0.0/content-slug-key.sql is the same text for public.</summary>
    public static string CreateSql(string schema) => $$"""
        CREATE OR REPLACE FUNCTION {{schema}}.barako_slug_key(content_type text, slug text) RETURNS text
            LANGUAGE sql IMMUTABLE PARALLEL SAFE
            AS $$ SELECT left(lower(content_type), 200) || chr(31) || left(lower(slug), 200) $$;
        CREATE OR REPLACE FUNCTION {{schema}}.barako_entry_slug_key(data jsonb) RETURNS text
            LANGUAGE sql IMMUTABLE PARALLEL SAFE
            AS $$
            SELECT {{schema}}.barako_slug_key(data ->> 'ContentType', (
                SELECT e.value
                FROM jsonb_each(CASE WHEN jsonb_typeof(data -> 'Data') = 'object' THEN data -> 'Data' ELSE '{}'::jsonb END) e
                WHERE lower(e.key) = 'slug' LIMIT 1) #>> '{}')
            $$;
        GRANT EXECUTE ON FUNCTION {{schema}}.barako_slug_key(text, text), {{schema}}.barako_entry_slug_key(jsonb) TO PUBLIC;
        ALTER TABLE {{schema}}.{{ContentTable}}
            ADD COLUMN IF NOT EXISTS {{Column}} text GENERATED ALWAYS AS ({{schema}}.barako_entry_slug_key(data)) STORED;
        CREATE INDEX IF NOT EXISTS {{Index}} ON {{schema}}.{{ContentTable}} (tenant_id, {{Column}});
        """;

    public static string DropSql(string schema) => $"""
        DROP INDEX IF EXISTS {schema}.{Index};
        ALTER TABLE IF EXISTS {schema}.{ContentTable} DROP COLUMN IF EXISTS {Column};
        DROP FUNCTION IF EXISTS {schema}.barako_entry_slug_key(jsonb);
        DROP FUNCTION IF EXISTS {schema}.barako_slug_key(text, text);
        """;

    /// <summary>
    /// Marten does not declare this column or the list columns, so left alone it would drop them under
    /// CreateOrUpdate, refuse to start under CreateOnly and report them to db-assert. Add only
    /// migrations leave them in place.
    /// </summary>
    public static void KeepColumn(IDocumentStore store) => Contents(store).AddOnlyMigrations = true;

    /// <summary>
    /// Add only migrations leave every undeclared column and index in place and report none of them.
    /// These are the ones core did not add itself (the slug key, <see cref="ListColumns"/>,
    /// <see cref="MissingSearchTextIndex"/> and <see cref="ScheduledEntryIndex"/>), which <c>db-assert</c>
    /// still has to fail on.
    /// </summary>
    public static async Task<IReadOnlyList<string>> OtherExtrasAsync(IDocumentStore store, CancellationToken ct)
    {
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        var delta = await Contents(store).FindDeltaAsync(connection, ct);
        return delta.WithheldDrops
            .Except(
                [
                    $"column {Column}", $"index {Index}", $"index {MissingSearchTextIndex.Name}",
                    $"index {ScheduledEntryIndex.Name}", .. ListColumns.Extras()
                ],
                StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Table Contents(IDocumentStore store) =>
        store.Storage.Database.AllObjects().OfType<Table>().Single(table => table.Identifier.Name == ContentTable);

    /// <summary>
    /// Reads from the catalog, once the schema has been applied, whether this database has the column
    /// and a valid index and lets this role call the function. Without them a lookup stays as it was.
    /// </summary>
    public static async Task CheckAsync(IDocumentStore store, CancellationToken ct)
    {
        var schema = store.Options.DatabaseSchemaName;
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "select exists (select 1 from pg_attribute where attrelid = to_regclass(@table) "
            + "and attname = @column and attgenerated = 's' and not attisdropped) "
            + "and coalesce((select indisvalid from pg_index where indexrelid = to_regclass(@index)), false) "
            + "and coalesce(has_function_privilege(to_regprocedure(@function), 'execute'), false)",
            connection);
        command.Parameters.AddWithValue("table", TableName(schema));
        command.Parameters.AddWithValue("column", Column);
        command.Parameters.AddWithValue("index", IndexName(schema));
        command.Parameters.AddWithValue("function", $"{schema}.barako_slug_key(text,text)");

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
