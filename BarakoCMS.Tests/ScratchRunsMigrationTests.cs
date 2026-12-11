using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// migrations/6.0.0/scratch-runs.sql creates the table the core declares for the scratch run ledger, so db-assert
/// finds nothing outstanding. Its rollback removes the table, and both can be run twice.
/// </summary>
/// <remarks>Run in a scratch schema standing in for public, as the other migration tests do.</remarks>
[Collection("Integration1")]
public class ScratchRunsMigrationTests
{
    private const string Table = "mt_doc_scratch_runs";

    private readonly IntegrationTestFixture _factory;

    public ScratchRunsMigrationTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_file_creates_the_table_the_host_declares_and_a_second_run_changes_nothing()
    {
        // The host's own table, from its first start.
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<ScratchRun>(Guid.NewGuid(), Ct);
        }

        var scratch = "scratch_runs_check_" + Guid.NewGuid().ToString("N")[..8];
        await using var connection = await OpenAsync();
        try
        {
            await ExecuteAsync(connection, $"CREATE SCHEMA {scratch}");
            var file = Scoped(await ReadAsync("scratch-runs.sql"), scratch);

            await ExecuteAsync(connection, file);
            await ExecuteAsync(connection, file);

            var declared = await ShapeAsync(connection, "public");
            declared.Should().NotBeEmpty("the host created the table, so there is something to compare with");
            (await ShapeAsync(connection, scratch)).Should().Equal(declared);
            declared.Should().NotContain(c => c.StartsWith("tenant_id"), "the ledger belongs to no tenant");
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP SCHEMA IF EXISTS {scratch} CASCADE");
        }
    }

    [Fact]
    public async Task The_rollback_removes_the_table_and_a_second_run_is_harmless()
    {
        var scratch = "scratch_runs_back_" + Guid.NewGuid().ToString("N")[..8];
        await using var connection = await OpenAsync();
        try
        {
            await ExecuteAsync(connection, $"CREATE SCHEMA {scratch}");
            await ExecuteAsync(connection, Scoped(await ReadAsync("scratch-runs.sql"), scratch));
            (await ShapeAsync(connection, scratch)).Should().NotBeEmpty();

            var rollback = Scoped(await ReadAsync("rollback-scratch-runs.sql"), scratch);
            await ExecuteAsync(connection, rollback);
            await ExecuteAsync(connection, rollback);

            (await ShapeAsync(connection, scratch)).Should().BeEmpty();
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP SCHEMA IF EXISTS {scratch} CASCADE");
        }
    }

    private static string Scoped(string sql, string scratch)
    {
        var scoped = sql.Replace("public.mt_doc_", $"{scratch}.mt_doc_");
        scoped.Should().NotContain("public.mt_doc_");
        return scoped;
    }

    private static async Task<List<string>> ShapeAsync(NpgsqlConnection connection, string schema)
    {
        var shape = new List<string>();
        await using var columns = new NpgsqlCommand(
            "select column_name || ' ' || data_type || ' ' || is_nullable || ' ' || coalesce(column_default, '') "
          + "from information_schema.columns where table_schema = @schema and table_name = @table order by column_name",
            connection);
        columns.Parameters.AddWithValue("schema", schema);
        columns.Parameters.AddWithValue("table", Table);
        await using var reader = await columns.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            shape.Add(reader.GetString(0));
        }

        return shape;
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_factory.ConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private static async Task<string> ReadAsync(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "migrations")))
        {
            directory = directory.Parent;
        }

        directory.Should().NotBeNull("the test binary should sit under the repository");
        return await File.ReadAllTextAsync(Path.Combine(directory!.FullName, "migrations", "6.0.0", name), Ct);
    }
}
