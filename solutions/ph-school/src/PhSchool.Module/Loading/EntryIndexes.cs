using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Logging;
using Npgsql;
using PhSchool.Module.Hooks;

namespace PhSchool.Module.Loading;

/// <summary>
/// The database indexes that keep a school quick as its records grow. Core keeps every entry of every type
/// and school in one table and indexes the type only, so finding one mark means reading all of them.
/// </summary>
/// <remarks>
/// Not declared to Marten as its own: in production it never adds an index to a table that exists and refuses
/// to start over one that is missing. The module makes them when it starts, and Marten is told to leave them alone.
/// </remarks>
internal static class EntryIndexes
{
    private const string OfOneType = "d.tenant_id, (d.data ->> 'ContentType')";

    /// <summary>The fields an entry is looked up by, and what is read together with them.</summary>
    private static readonly IReadOnlyDictionary<string, string?> ByField = new Dictionary<string, string?>
    {
        ["Enrolment"] = "Day", ["Section"] = "Day", ["Class"] = null, ["Item"] = null, ["Learner"] = null, ["SchoolYear"] = null,
        ["Statement"] = null, ["Voids"] = null, ["Lrn"] = null,
    };

    /// <summary>The indexes by name, each with what comes after <c>on</c>.</summary>
    public static IReadOnlyDictionary<string, string> All { get; } = ByField
        .Select(f => (Name: Named(f.Key), Columns: f.Value is null ? $"({EntrySql.Text(f.Key)})" : $"({EntrySql.Text(f.Key)}), ({EntrySql.Text(f.Value)})", Where: Has(f.Key)))
        .Append((Name: Named("Receipt"), Columns: $"({ReceiptNumbers.NumberSql})", Where: ReceiptNumbers.IsPaymentSql))
        // The column list of an index has no table name to go by.
        .ToDictionary(i => i.Name, i => $"({OfOneType}, {i.Columns}) where {i.Where}".Replace("d.", string.Empty, StringComparison.Ordinal));

    public static bool Has(string field, out string condition)
    {
        condition = ByField.ContainsKey(field) ? Has(field) : string.Empty;
        return condition.Length > 0;
    }

    /// <summary>Makes the indexes that are missing. The first start after an update waits for it.</summary>
    /// <returns>The names of the ones made.</returns>
    public static async Task<IReadOnlyList<string>> CreateMissingAsync(IDocumentStore store, ILogger logger, CancellationToken ct)
    {
        var table = $"{store.Options.DatabaseSchemaName}.mt_doc_contents";
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Two hosts that start together take turns.
        await RunAsync(connection, "select pg_advisory_xact_lock(hashtextextended('phschool:indexes', 0))", ct);
        var missing = new List<string>();
        foreach (var name in All.Keys)
        {
            await using var find = new NpgsqlCommand("select to_regclass(@name) is null", connection);
            find.Parameters.AddWithValue("name", $"{store.Options.DatabaseSchemaName}.{name}");
            if (await find.ExecuteScalarAsync(ct) is true)
            {
                missing.Add(name);
            }
        }

        if (missing.Count > 0)
        {
            logger.LogInformation("Making {Count} database indexes for school records. With many records this takes some minutes, once.", missing.Count);
            foreach (var name in missing)
            {
                await RunAsync(connection, $"create index {name} on {table} using btree {All[name]}", ct);
            }

            // PostgreSQL knows how a field is spread only once it has looked.
            await RunAsync(connection, $"analyze {table}", ct);
        }

        await transaction.CommitAsync(ct);
        return missing;
    }

    /// <summary>Keeps Marten from dropping what it did not make.</summary>
    public static void LeaveAlone(StoreOptions options)
    {
        foreach (var name in All.Keys)
        {
            options.Schema.For<Content>().IgnoreIndex(name);
        }
    }

    private static string Has(string field) => $"{EntrySql.Text(field)} is not null";

    private static string Named(string field) => $"phschool_contents_by_{field.ToLowerInvariant()}";

    private static async Task RunAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct);
    }
}
