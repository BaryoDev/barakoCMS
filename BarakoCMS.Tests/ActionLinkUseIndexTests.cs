using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A workflow run waiting for a link asks, on each transition of its entry, whether a confirmed link
/// names that entry. The index that serves the read is declared in the mapping and shipped as a
/// migration file for a database that already has the table.
/// </summary>
/// <remarks>
/// The file is run against a copy of the table in a scratch schema, and the index Postgres reports
/// for it, name included, is compared with the one it reports for the table Marten built.
/// </remarks>
[Collection("Integration2")]
public class ActionLinkUseIndexTests
{
    private const string Table = "mt_doc_action_link_uses";
    private const string Index = "mt_doc_action_link_uses_idx_content_id";
    private const string Up = "action-link-use-content-id-index.sql";
    private const string Down = "rollback-action-link-use-content-id-index.sql";

    private readonly IntegrationTestFixture _factory;

    public ActionLinkUseIndexTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Confirmed_links_have_a_partial_index_on_the_entry_and_the_tenant()
    {
        await EnsureTableAsync();
        await using var connection = await OpenAsync();

        var live = await IndexesAsync(connection, "public", Index);

        live.Should().HaveCount(1);
        live[0].Should().Contain("ContentId").And.Contain("uuid").And.Contain("WHERE");
        live[0].Should().EndWith("IS NOT NULL)", "only the marks that name an entry are indexed");
        live[0].Should().Contain("tenant_id", "the index is per tenant");
    }

    [Fact]
    public async Task The_migration_builds_the_index_Marten_creates()
    {
        await EnsureTableAsync();
        var scratch = NewScratchName();
        var sql = Scoped(await MigrationAsync(Up), scratch);

        await using var connection = await OpenAsync();
        try
        {
            var live = await IndexesAsync(connection, "public", Index);
            live.Should().HaveCount(1, "core declares this index under this name");

            await PrepareAsync(connection, scratch);
            await ExecuteAsync(connection, sql);

            var built = await IndexesAsync(connection, scratch, Index);
            built.Should().HaveCount(1, "the file should create the index under the name Marten gives it");
            built[0].Replace($"{scratch}.", "public.").Should().Be(live[0]);
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP SCHEMA IF EXISTS {scratch} CASCADE");
        }
    }

    [Fact]
    public async Task The_migration_can_run_twice_and_the_rollback_drops_the_index()
    {
        await EnsureTableAsync();
        var scratch = NewScratchName();
        var upSql = Scoped(await MigrationAsync(Up), scratch);
        var down = await MigrationAsync(Down);
        down.Should().Contain($"DROP INDEX IF EXISTS public.{Index};");
        var downSql = down.Replace("DROP INDEX IF EXISTS public.", $"DROP INDEX IF EXISTS {scratch}.");

        await using var connection = await OpenAsync();
        try
        {
            await PrepareAsync(connection, scratch);

            await ExecuteAsync(connection, upSql);
            await ExecuteAsync(connection, upSql);
            (await IndexesAsync(connection, scratch, Index)).Should().HaveCount(1);

            await ExecuteAsync(connection, downSql);
            await ExecuteAsync(connection, downSql);
            (await IndexesAsync(connection, scratch, Index)).Should().BeEmpty();
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP SCHEMA IF EXISTS {scratch} CASCADE");
        }
    }

    private static string NewScratchName() => "link_index_" + Guid.NewGuid().ToString("N")[..8];

    private static async Task PrepareAsync(NpgsqlConnection connection, string scratch) =>
        await ExecuteAsync(connection, $"CREATE SCHEMA {scratch}; CREATE TABLE {scratch}.{Table} (LIKE public.{Table} INCLUDING DEFAULTS);");

    private async Task EnsureTableAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        await store.Storage.Database.EnsureStorageExistsAsync(typeof(ActionLinkUse), Ct);
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_factory.ConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task<List<string>> IndexesAsync(NpgsqlConnection connection, string schema, string index)
    {
        var found = new List<string>();
        await using var command = new NpgsqlCommand(
            "select indexdef from pg_indexes where schemaname = @schema and tablename = @table and indexname = @index",
            connection);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", Table);
        command.Parameters.AddWithValue("index", index);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            found.Add(reader.GetString(0));
        }

        return found;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    /// <summary>The file with the table moved into a scratch schema.</summary>
    private static string Scoped(string sql, string scratch)
    {
        var scoped = sql.Replace($"public.{Table}", $"{scratch}.{Table}");
        scoped.Should().NotBe(sql, "the file should name the schema it works in as public");
        return scoped;
    }

    private static async Task<string> MigrationAsync(string file) =>
        await File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "migrations", "6.0.0", file), Ct);
}
