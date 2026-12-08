using FluentAssertions;
using Npgsql;

namespace BarakoCMS.Tests;

/// <summary>
/// A private copy of a shared Marten table, in a schema of its own, for a test that reads a query plan.
/// </summary>
/// <remarks>
/// Postgres picks a plan from the table's statistics, and the statistics come from the rows and the
/// order the heap holds them in. The shared table holds what every earlier test left, so a plan read
/// from it can change from run to run. The copy starts empty, takes the indexes the shared table has,
/// and holds only what the test seeds. The caller drops the schema when it is done.
/// </remarks>
internal static class ScratchTable
{
    public static string NewSchema(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// An empty copy of <c>public.{table}</c> with its columns, defaults and not null columns. It has no
    /// indexes, keys, foreign keys or sequence ownership, and autovacuum is off so no maintenance
    /// run can change its statistics.
    /// </summary>
    public static async Task CreateAsync(NpgsqlConnection connection, string scratch, string table)
    {
        await ExecuteAsync(connection, $"CREATE SCHEMA {scratch}");
        await ExecuteAsync(connection, $"CREATE TABLE {scratch}.{table} (LIKE public.{table} INCLUDING DEFAULTS)");
        await ExecuteAsync(connection, $"ALTER TABLE {scratch}.{table} SET (autovacuum_enabled = false)");
    }

    /// <summary>
    /// Builds on the copy every index the shared table has, from the shared table's own definitions,
    /// except the names in <paramref name="except"/>. Then it compares what the copy has with what it
    /// was meant to get. <paramref name="expected"/> names indexes the shared table must have, so the
    /// comparison cannot pass on two empty sets.
    /// </summary>
    public static async Task CopyIndexesAsync(
        NpgsqlConnection connection, string scratch, string table,
        IReadOnlyCollection<string> expected, IReadOnlyCollection<string>? except = null)
    {
        expected.Should().NotBeEmpty("a copy that has to carry indexes has to say which");

        var shared = await IndexDefinitionsAsync(connection, "public", table);
        var declared = new SortedDictionary<string, string>(
            shared.Where(p => except is null || !except.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value),
            StringComparer.Ordinal);
        declared.Should().ContainKeys(expected, "the mapping should declare these indexes on {0}", table);

        foreach (var definition in declared.Values)
        {
            await ExecuteAsync(connection, definition.Replace($"public.{table}", $"{scratch}.{table}"));
        }

        (await IndexDefinitionsAsync(connection, scratch, table)).Should().Equal(declared,
            "the copy has to carry the indexes the shared table has, or this tests something else");
    }

    /// <summary>
    /// Index name to definition for one schema's copy of the table, with the schema written as
    /// <c>public</c> so two schemas compare.
    /// </summary>
    public static async Task<SortedDictionary<string, string>> IndexDefinitionsAsync(
        NpgsqlConnection connection, string schema, string table)
    {
        await using var command = new NpgsqlCommand(
            "select indexname, indexdef from pg_indexes where schemaname = @schema and tablename = @table", connection);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);

        var definitions = new SortedDictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(CancellationToken.None))
        {
            definitions[reader.GetString(0)] = reader.GetString(1).Replace($"{schema}.{table}", $"public.{table}");
        }

        return definitions;
    }

    /// <summary>Runs one statement. It ignores the test token, so cleanup runs after a cancel.</summary>
    public static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
