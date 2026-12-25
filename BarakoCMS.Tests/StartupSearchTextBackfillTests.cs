using System.Net;
using System.Text.Json;
using barakoCMS.Data;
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
/// What a start costs when no entry is missing its search text, and what a slow or failed fill of the
/// ones that are does to the start.
/// </summary>
/// <remarks>
/// Each test has a database of its own, because the fill reads every entry of the default tenant and
/// the triggers here would hold up any other test. Serial, because one of them reads Console.Out.
/// </remarks>
[Collection("IntegrationSerial")]
public class StartupSearchTextBackfillTests
{
    private const string Type = "startup_search_text";
    private const string DidNotComplete = "SearchText backfill DID NOT COMPLETE";
    private const int BlockedFill = 867001;

    private readonly IntegrationTestFixture _factory;

    public StartupSearchTextBackfillTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_start_check_reads_no_entry_when_every_entry_has_its_search_text(bool walled)
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using var app = walled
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
    public async Task A_fill_that_fails_is_reported_and_does_not_fail_the_seed()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using var app = await SlugLookupIndexTests.StartAsync(database.ConnectionString);
        var entry = await SaveEntryAsync(app.Services.GetRequiredService<IDocumentStore>(), searchText: null);
        await OnEveryUpdateAsync(database, "raise exception 'refused by the test'");

        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);
        try
        {
            var seed = async () => await DataSeeder.SeedAsync(app);
            await seed.Should().NotThrowAsync("roles and users are there, so the site can serve");
        }
        finally
        {
            Console.SetOut(original);
        }

        output.ToString().Should().Contain(DidNotComplete)
            .And.NotContain("Seeding complete!", "a half filled site must not look complete");
        (await database.IsTrueAsync(SearchTextIsMissing(entry))).Should().BeTrue();
    }

    [Fact]
    public async Task The_host_is_ready_while_the_fill_is_still_waiting()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        Guid entry;
        await using (var first = await SlugLookupIndexTests.StartAsync(database.ConnectionString))
        {
            entry = await SaveEntryAsync(first.Services.GetRequiredService<IDocumentStore>(), searchText: null);
        }

        await OnEveryUpdateAsync(database, $"perform pg_advisory_xact_lock({BlockedFill})");
        await using var blocker = new NpgsqlConnection(database.ConnectionString);
        await blocker.OpenAsync(Ct);
        await RunAsync(blocker, $"select pg_advisory_lock({BlockedFill})");

        var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) { CommandTimeout = 20 };
        var port = StartupSeedReadinessTests.FreePort();
        using var host = StartupSeedReadinessTests.StartHost(connectionString.ConnectionString, port);
        var stdout = host.StandardOutput.ReadToEndAsync(Ct);
        var stderr = host.StandardError.ReadToEndAsync(Ct);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var ready = await StartupSeedReadinessTests.WaitForReadyAsync(client, host);
            if (!ready)
            {
                host.Kill(entireProcessTree: true);
                Assert.Fail($"the host never reported ready.\nstdout:\n{await stdout}\nstderr:\n{await stderr}");
            }

            (await database.IsTrueAsync(SearchTextIsMissing(entry))).Should().BeTrue(
                "the fill is held, so readiness did not wait for it");

            await RunAsync(blocker, $"select pg_advisory_unlock({BlockedFill})");
            await database.WaitForAsync(SearchTextIs(entry, "hello from before"), "the held fill finish");
            (await client.GetAsync("/health/ready", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill(entireProcessTree: true);
            }

            await host.WaitForExitAsync(Ct);
            await stdout;
            await stderr;
        }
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

    /// <summary>Copies of one saved entry, so the table is large enough for the planner to choose.</summary>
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

    /// <summary>Runs a statement before each update of an entry, which in these databases only the fill makes.</summary>
    private static Task OnEveryUpdateAsync(MigrationScratchDatabase database, string statement) =>
        database.ExecuteAsync(
            "create function public.fill_hook() returns trigger language plpgsql as "
            + $"$hook$ begin {statement}; return new; end $hook$; "
            + "create trigger fill_hook before update on public.mt_doc_contents "
            + "for each row execute function public.fill_hook()");

    private static string SearchTextIs(Guid id, string text) =>
        $"select data ->> 'SearchText' = '{text}' from public.mt_doc_contents where id = '{id}'";

    private static string SearchTextIsMissing(Guid id) =>
        $"select data ->> 'SearchText' is null from public.mt_doc_contents where id = '{id}'";

    private static async Task RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
