using System.Text.Json;
using barakoCMS.Data;
using barakoCMS.Extensions;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// What a start reads when no entry is missing its search text, and that one which is still gets it.
/// </summary>
/// <remarks>
/// Each test has a database of its own, because the fill reads every entry of the default tenant.
/// </remarks>
[Collection("Integration2")]
public class StartupSearchTextBackfillTests
{
    private const string Type = "startup_search_text";

    private readonly IntegrationTestFixture _factory;

    public StartupSearchTextBackfillTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_start_check_reads_no_entry_when_every_entry_has_its_search_text(bool walled)
    {
        // The walled host makes a database of its own.
        await using var database = walled ? null : await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using var app = database is null
            ? await EnforcedDatabaseHost.BuildAsync(_factory.ConnectionString, Ct, modules => modules.Discover = false)
            : await SlugLookupIndexTests.StartAsync(database.ConnectionString);
        var store = app.Services.GetRequiredService<IDocumentStore>();
        var template = await SaveEntryAsync(store, searchText: "already there");
        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await CopyAsync(connection, template, 10_000);

        var logger = new CapturingMartenLogger();
        await using var session = store.LightweightSession(StorageConstants.DefaultTenantId);
        session.Logger = logger;
        await DataSeeder.BackfillSearchTextAsync(session, Ct);

        var sent = logger.RawCommands.Single(c => c.Sql.Contains("mt_doc_contents", StringComparison.Ordinal));
        (await BoundByPolicyAsync(connection)).Should().Be(walled);
        var plan = await ExplainAsync(connection, sent);

        plan.Should().Contain("mt_doc_contents", "the plan has to be the one of the content table");
        using var parsed = JsonDocument.Parse(plan);
        EntriesRead(parsed.RootElement[0].GetProperty("Plan")).Should().Be(0,
            "nothing is missing, so the check has no entry to look at. Plan was:\n{0}", plan);
    }

    [Fact]
    public async Task An_entry_with_no_search_text_is_still_filled_at_start()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using var app = await SlugLookupIndexTests.StartAsync(database.ConnectionString);
        var entry = await SaveEntryAsync(app.Services.GetRequiredService<IDocumentStore>(), searchText: null);

        await DataSeeder.SeedAsync(app);

        (await database.IsTrueAsync(SearchTextIs(entry, "hello from before"))).Should().BeTrue();
    }

    [Fact]
    public async Task A_new_database_has_the_index_the_upgrade_file_builds()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using var app = await SlugLookupIndexTests.StartAsync(database.ConnectionString);
        var fresh = await IndexDefinitionAsync(database);
        fresh.Should().Contain("(tenant_id, id)").And.Contain("IS NULL");
        (await SlugKey.OtherExtrasAsync(app.Services.GetRequiredService<IDocumentStore>(), Ct))
            .Should().BeEmpty("db-assert must not fail on an index core made");
        (await app.RunBarakoCommandsAsync(["db-assert"])).Should().Be(0);

        await database.ExecuteAsync(await MigrationAsync("rollback-content-missing-search-text-index.sql"));
        (await IndexDefinitionAsync(database)).Should().BeNull();

        var up = await MigrationAsync("content-missing-search-text-index.sql");
        await database.ExecuteAsync(up);
        await database.ExecuteAsync(up);
        (await IndexDefinitionAsync(database)).Should().Be(fresh);
    }

    private static Task<string> MigrationAsync(string file) =>
        File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "migrations", "6.0.0", file), Ct);

    private static async Task<string?> IndexDefinitionAsync(MigrationScratchDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "select indexdef from pg_indexes where schemaname = 'public' "
            + "and indexname = 'mt_doc_contents_idx_no_search_text'", connection);
        return await command.ExecuteScalarAsync(Ct) as string;
    }

    private static async Task<Guid> SaveEntryAsync(IDocumentStore store, string? searchText)
    {
        await using var session = store.LightweightSession(StorageConstants.DefaultTenantId);
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = Type,
            DisplayName = Type,
            Fields = [new() { Name = "Title", DisplayName = "Title", Type = "string", Sensitivity = SensitivityLevel.Public }],
        });
        var entry = new Content
        {
            Id = Guid.NewGuid(),
            ContentType = Type,
            Status = ContentStatus.Published,
            Sensitivity = SensitivityLevel.Public,
            Data = new() { ["Title"] = "hello from before" },
            SearchText = searchText,
        };
        session.Store(entry);
        await session.SaveChangesAsync(Ct);
        return entry.Id;
    }

    /// <summary>
    /// Copies of one saved entry. The choice between the indexes does not turn on chance: after the
    /// analyze the partial index holds no entry and a read of it costs a page or two, while the primary
    /// key walks all 10,000 and filters each. Too few entries match by the planner's estimate to fill a
    /// batch, so it cannot expect that walk to stop early.
    /// </summary>
    private static async Task CopyAsync(NpgsqlConnection connection, Guid template, int copies)
    {
        await RunAsync(connection, $"select set_config('app.tenant_id', '{StorageConstants.DefaultTenantId}', false)");
        await RunAsync(connection,
            "insert into public.mt_doc_contents (tenant_id, id, data) "
            + "select tenant_id, gen_random_uuid(), data from public.mt_doc_contents, "
            + $"generate_series(1, {copies}) where id = '{template}'");
        await RunAsync(connection, "vacuum (analyze) public.mt_doc_contents");
    }

    private static async Task<bool> BoundByPolicyAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("select row_security_active('public.mt_doc_contents')", connection);
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<string> ExplainAsync(
        NpgsqlConnection connection, (string Sql, NpgsqlParameter[] Parameters) sent)
    {
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, FORMAT JSON) " + sent.Sql, connection);
        command.Parameters.AddRange(sent.Parameters);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>The entries the plan's scans of the content table looked at, kept or thrown away.</summary>
    private static double EntriesRead(JsonElement node)
    {
        double Number(string name) => node.TryGetProperty(name, out var value) ? value.GetDouble() : 0;

        var read = node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "mt_doc_contents"
            ? (Number("Actual Rows") + Number("Rows Removed by Filter") + Number("Rows Removed by Index Recheck"))
              * Number("Actual Loops")
            : 0;
        return node.TryGetProperty("Plans", out var children)
            ? read + children.EnumerateArray().Sum(child => EntriesRead(child))
            : read;
    }

    private static string SearchTextIs(Guid id, string text) =>
        $"select data ->> 'SearchText' = '{text}' from public.mt_doc_contents where id = '{id}'";

    private static async Task RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
