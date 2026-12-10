using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// Waking the runs parked on an entry reads by the key they are parked on. The index that serves it is
/// declared in the mapping and shipped as a migration file for a database that already has the table,
/// and the rollback ends the runs that are waiting before an older build starts.
/// </summary>
/// <remarks>
/// The files run against a copy of the table in a scratch schema, and the index Postgres reports for
/// it, name and predicate included, is compared with the one it reports for the table Marten built.
/// </remarks>
[Collection("Integration1")]
public class WorkflowRunParkedKeyIndexTests
{
    private const string Table = "mt_doc_workflow_runs";
    private const string Index = "mt_doc_workflow_runs_idx_parked_key";
    private const string Up = "workflow-run-parked-key-index.sql";
    private const string Down = "rollback-workflow-run-parked-key-index.sql";

    private readonly IntegrationTestFixture _factory;

    public WorkflowRunParkedKeyIndexTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Runs_have_a_partial_index_on_the_parked_key_and_the_tenant()
    {
        await EnsureTableAsync();
        await using var connection = await OpenAsync();

        var live = await IndexesAsync(connection, "public", Index);

        live.Should().HaveCount(1);
        live[0].Should().Contain("ParkedKey").And.Contain("WHERE", "only parked runs have a key");
        live[0].Should().Contain("IS NOT NULL");
        live[0].Should().Contain("tenant_id");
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
        var downSql = Scoped(await MigrationAsync(Down), scratch);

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

    /// <summary>
    /// A release without the Wait step does not know the Parked status, so the rollback ends the runs
    /// that wait: the run, the waiting step and the steps behind it are Cancelled, with the reason on
    /// the step. A run that reads Running with a parked step behind a retried one is ended too, its running
    /// step as Unknown. What already ran keeps its outcome, and a run with nothing parked is left alone.
    /// </summary>
    [Fact]
    public async Task The_rollback_cancels_the_waiting_runs_and_leaves_the_rest()
    {
        await EnsureTableAsync();
        var scratch = NewScratchName();
        var downSql = Scoped(await MigrationAsync(Down), scratch);

        await using var connection = await OpenAsync();
        try
        {
            await PrepareAsync(connection, scratch);
            await ExecuteAsync(connection,
                $"INSERT INTO {scratch}.{Table} (id, data, tenant_id) VALUES "
                + "('00000000-0000-0000-0000-000000000001', jsonb_build_object('Status', 6, 'ParkedKey', 'k', 'NextDueAt', '2026-12-30T00:00:00+00:00', "
                + "'Actions', jsonb_build_array("
                + "jsonb_build_object('Ordinal', 0, 'Status', 2), "
                + "jsonb_build_object('Ordinal', 1, 'Status', 7, 'Wait', jsonb_build_object('Key', 'k')), "
                + "jsonb_build_object('Ordinal', 2, 'Status', 0))), 'a'), "
                + "('00000000-0000-0000-0000-000000000002', jsonb_build_object('Status', 0, 'Actions', jsonb_build_array(jsonb_build_object('Ordinal', 0, 'Status', 0))), 'a'), "
                // A run that reads Running because a step ahead of its parked one was retried.
                + "('00000000-0000-0000-0000-000000000003', jsonb_build_object('Status', 1, 'ParkedKey', 'k', 'NextDueAt', '2026-12-30T00:00:00+00:00', "
                + "'Actions', jsonb_build_array("
                + "jsonb_build_object('Ordinal', 0, 'Status', 1, 'LeasedBy', 'node'), "
                + "jsonb_build_object('Ordinal', 1, 'Status', 7, 'Wait', jsonb_build_object('Key', 'k')), "
                + "jsonb_build_object('Ordinal', 2, 'Status', 0))), 'a')");

            await ExecuteAsync(connection, downSql);
            await ExecuteAsync(connection, downSql);

            var waiting = await ReadAsync(connection, scratch, "00000000-0000-0000-0000-000000000001");
            waiting.RootElement.GetProperty("Status").GetInt32().Should().Be(5, "Cancelled");
            waiting.RootElement.TryGetProperty("CancelledAt", out var cancelledAt).Should().BeTrue();
            cancelledAt.GetString().Should().NotBeNullOrEmpty();
            waiting.RootElement.GetProperty("ParkedKey").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
            var actions = waiting.RootElement.GetProperty("Actions").EnumerateArray().ToList();
            actions.Select(a => a.GetProperty("Status").GetInt32()).Should().Equal(2, 6, 6);
            actions.Select(a => a.GetProperty("Ordinal").GetInt32()).Should().Equal(0, 1, 2);
            actions[1].GetProperty("Error").GetString().Should().Contain("rollback");

            var untouched = await ReadAsync(connection, scratch, "00000000-0000-0000-0000-000000000002");
            untouched.RootElement.GetProperty("Status").GetInt32().Should().Be(0);

            var behind = await ReadAsync(connection, scratch, "00000000-0000-0000-0000-000000000003");
            behind.RootElement.GetProperty("Status").GetInt32().Should().Be(5, "a run with a parked step is ended whatever the run reads");
            behind.RootElement.GetProperty("ParkedKey").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
            var steps = behind.RootElement.GetProperty("Actions").EnumerateArray().ToList();
            steps.Select(a => a.GetProperty("Status").GetInt32()).Should().Equal(4, 6, 6);
            steps[0].GetProperty("LeasedBy").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP SCHEMA IF EXISTS {scratch} CASCADE");
        }
    }

    [Fact]
    public async Task The_used_callback_key_has_a_partial_index_the_migration_builds_and_the_rollback_drops()
    {
        const string used = "mt_doc_workflow_runs_idx_used_callback_key";
        await EnsureTableAsync();
        var scratch = NewScratchName();
        var upSql = Scoped(await MigrationAsync("workflow-run-used-callback-key-index.sql"), scratch);
        var downSql = Scoped(await MigrationAsync("rollback-workflow-run-used-callback-key-index.sql"), scratch);

        await using var connection = await OpenAsync();
        try
        {
            var live = await IndexesAsync(connection, "public", used);
            live.Should().HaveCount(1, "core declares this index under this name");
            live[0].Should().Contain("UsedCallbackKey").And.Contain("IS NOT NULL").And.Contain("tenant_id");

            await PrepareAsync(connection, scratch);
            await ExecuteAsync(connection, upSql);
            await ExecuteAsync(connection, upSql);

            var built = await IndexesAsync(connection, scratch, used);
            built.Should().HaveCount(1);
            built[0].Replace($"{scratch}.", "public.").Should().Be(live[0]);

            await ExecuteAsync(connection, downSql);
            await ExecuteAsync(connection, downSql);
            (await IndexesAsync(connection, scratch, used)).Should().BeEmpty();
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP SCHEMA IF EXISTS {scratch} CASCADE");
        }
    }

    private static async Task<System.Text.Json.JsonDocument> ReadAsync(NpgsqlConnection connection, string schema, string id)
    {
        await using var command = new NpgsqlCommand($"select data::text from {schema}.{Table} where id = '{id}'", connection);
        var text = (string?)await command.ExecuteScalarAsync(Ct);
        return System.Text.Json.JsonDocument.Parse(text!);
    }

    private static string NewScratchName() => "parked_index_" + Guid.NewGuid().ToString("N")[..8];

    private static async Task PrepareAsync(NpgsqlConnection connection, string scratch) =>
        await ExecuteAsync(connection, $"CREATE SCHEMA {scratch}; CREATE TABLE {scratch}.{Table} (LIKE public.{Table} INCLUDING DEFAULTS);");

    private async Task EnsureTableAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        await store.Storage.Database.EnsureStorageExistsAsync(typeof(WorkflowRun), Ct);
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
            found.Add(reader.GetString(0));
        return found;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    /// <summary>The file with the table and the index moved into a scratch schema.</summary>
    private static string Scoped(string sql, string scratch)
    {
        var scoped = sql.Replace($"public.{Table}", $"{scratch}.{Table}");
        scoped.Should().NotBe(sql, "the file should name the schema it works in as public");
        return scoped;
    }

    private static async Task<string> MigrationAsync(string file) =>
        await File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "migrations", "6.0.0", file), Ct);
}
