using System.Text.Json;
using barakoCMS.Events;
using barakoCMS.Extensions;
using barakoCMS.Features.Overview;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Infrastructure.Services;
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
/// What a scheduled publishing check reads when nothing is scheduled, and that it still finds what is due.
/// </summary>
/// <remarks>
/// Each test has a database of its own, because the plan depends on the whole content table.
/// </remarks>
[Collection("Integration2")]
public class ScheduledSweepIndexTests
{
    private const string Type = "scheduled_sweep_index";
    private const string OtherTenant = "scheduled_sweep_other";

    private readonly IntegrationTestFixture _factory;

    public ScheduledSweepIndexTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_with_nothing_scheduled_reads_no_entry(bool walled)
    {
        // The walled host makes a database of its own.
        await using var database = walled ? null : await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using var app = await HostAsync(database);
        var store = app.Services.GetRequiredService<IDocumentStore>();
        for (var batch = 0; batch < 3; batch++)
        {
            var published = Enumerable.Range(0, 1_000).Select(_ => NewEntry(ContentStatus.Published)).ToArray();
            await SeedAsync(store, StorageConstants.DefaultTenantId, published);
        }

        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await RunAsync(connection, $"select set_config('app.tenant_id', '{StorageConstants.DefaultTenantId}', false)");
        await RunAsync(connection, "vacuum (analyze) public.mt_doc_contents");

        var logger = new CapturingMartenLogger();
        await using var session = store.LightweightSession(StorageConstants.DefaultTenantId);
        session.Logger = logger;
        (await ScheduledContentService.SweepTenantAsync(session, DateTime.UtcNow, Ct)).Should().Be(0);

        var sent = logger.RawCommands.Single(c => c.Sql.Contains("mt_doc_contents", StringComparison.Ordinal));
        (await BoundByPolicyAsync(connection)).Should().Be(walled);
        var plan = await ExplainAsync(connection, sent);

        // No planner setting is forced. The schedule index holds none of these entries, so reading it
        // is what the planner picks by cost, and forcing it would hide the choice under test.
        plan.Should().Contain("mt_doc_contents_idx_scheduled").And.NotContain("Seq Scan");
        using var parsed = JsonDocument.Parse(plan);
        EntriesRead(parsed.RootElement[0].GetProperty("Plan")).Should().Be(0,
            "nothing is scheduled, so the check has no entry to look at. Plan was:\n{0}", plan);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_applies_each_due_schedule_of_its_tenant_and_no_other(bool walled)
    {
        await using var database = walled ? null : await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        await using var app = await HostAsync(database);
        var store = app.Services.GetRequiredService<IDocumentStore>();
        var past = DateTime.UtcNow.AddMinutes(-5);
        var publish = NewEntry(ContentStatus.Scheduled, publishAt: past);
        var unpublish = NewEntry(ContentStatus.Published, unpublishAt: past);
        var restrict = NewEntry(ContentStatus.Published, sensitivityAt: past);
        var later = NewEntry(ContentStatus.Scheduled, publishAt: DateTime.UtcNow.AddDays(1));
        var elsewhere = NewEntry(ContentStatus.Scheduled, publishAt: past);
        await SeedAsync(store, StorageConstants.DefaultTenantId, publish, unpublish, restrict, later);
        await SeedAsync(store, OtherTenant, elsewhere);

        (await SweepAsync(store, StorageConstants.DefaultTenantId)).Should().Be(3);

        (await LoadAsync(store, StorageConstants.DefaultTenantId, publish)).Status.Should().Be(ContentStatus.Published);
        (await LoadAsync(store, StorageConstants.DefaultTenantId, unpublish)).Status.Should().Be(ContentStatus.Archived);
        (await LoadAsync(store, StorageConstants.DefaultTenantId, restrict)).Sensitivity
            .Should().Be(SensitivityLevel.Sensitive);
        (await LoadAsync(store, StorageConstants.DefaultTenantId, later)).Status.Should().Be(ContentStatus.Scheduled);
        (await LoadAsync(store, OtherTenant, elsewhere)).Status.Should().Be(ContentStatus.Scheduled);
        (await SweepAsync(store, OtherTenant)).Should().Be(1, "it was due, so only its tenant kept it back");
    }

    [Fact]
    public async Task With_the_wall_on_the_schedule_index_can_serve_the_overview_count_of_due_entries()
    {
        await using var app = await HostAsync(null);
        var store = app.Services.GetRequiredService<IDocumentStore>();
        var now = DateTime.UtcNow;
        await SeedAsync(store, StorageConstants.DefaultTenantId,
            NewEntry(ContentStatus.Scheduled, publishAt: now.AddDays(-1)),
            NewEntry(ContentStatus.Scheduled, publishAt: now.AddHours(1)),
            NewEntry(ContentStatus.Scheduled, publishAt: now.AddDays(30)),
            NewEntry(ContentStatus.Scheduled));
        // Enough entries with no time that the schedule index is far smaller than the primary key.
        var published = Enumerable.Range(0, 1_000).Select(_ => NewEntry(ContentStatus.Published)).ToArray();
        await SeedAsync(store, StorageConstants.DefaultTenantId, published);

        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await RunAsync(connection, $"select set_config('app.tenant_id', '{StorageConstants.DefaultTenantId}', false)");
        await RunAsync(connection, "vacuum (analyze) public.mt_doc_contents");

        var logger = new CapturingMartenLogger();
        await using var session = store.LightweightSession(StorageConstants.DefaultTenantId);
        session.Logger = logger;
        var sources = await OverviewReads.AllContentAsync(session, Ct);
        var (due, overdue) = await OverviewReads.CountDueAsync(sources, DateTimeOffset.UtcNow, Ct);

        due.Should().Be(2);
        overdue.Should().Be(1);
        var sent = logger.RawCommands.Single(c => c.Sql.Contains("mt_doc_contents", StringComparison.Ordinal));
        (await BoundByPolicyAsync(connection)).Should().BeTrue();

        // The planner has no statistics for the times, so it takes almost every entry to have one and
        // picks a sequential scan by cost. With that off, the plan shows whether the index can serve
        // the statement at all.
        await RunAsync(connection, "set enable_seqscan = off");
        var plan = await ExplainAsync(connection, sent);

        plan.Should().Contain("mt_doc_contents_idx_scheduled").And.NotContain("Seq Scan");
        using var parsed = JsonDocument.Parse(plan);
        EntriesRead(parsed.RootElement[0].GetProperty("Plan")).Should().Be(3,
            "only the entries with a time are in the index. Plan was:\n{0}", plan);
    }

    [Fact]
    public async Task A_new_database_has_the_index_the_upgrade_file_builds()
    {
        await using var database = await MigrationScratchDatabase.CreateAsync(_factory, started: false);
        string? fresh;
        // db-assert disposes the host it runs on, so each run of it has a host of its own.
        await using (var app = await HostAsync(database))
        {
            fresh = await IndexDefinitionAsync(database);
            fresh.Should().Contain("(tenant_id, id)").And.Contain("ScheduledPublishAt")
                .And.Contain("ScheduledUnpublishAt").And.Contain("ScheduledSensitivityAt");
            (await SlugKey.OtherExtrasAsync(app.Services.GetRequiredService<IDocumentStore>(), Ct))
                .Should().BeEmpty("db-assert must not fail on an index core made");
            (await app.RunBarakoCommandsAsync(["db-assert"])).Should().Be(0);
        }

        await database.ExecuteAsync(await MigrationAsync("rollback-content-schedule-index.sql"));

        // An upgraded database that has not run the file yet.
        await using var upgraded = await HostAsync(database);
        (await IndexDefinitionAsync(database)).Should().BeNull("a start leaves an existing content table as it is");
        var store = upgraded.Services.GetRequiredService<IDocumentStore>();
        await SeedAsync(store, StorageConstants.DefaultTenantId,
            NewEntry(ContentStatus.Scheduled, publishAt: DateTime.UtcNow.AddMinutes(-5)));
        (await SweepAsync(store, StorageConstants.DefaultTenantId)).Should().Be(1);
        (await upgraded.RunBarakoCommandsAsync(["db-assert"])).Should().Be(0);

        var up = await MigrationAsync("content-schedule-index.sql");
        await database.ExecuteAsync(up);
        await database.ExecuteAsync(up);
        (await IndexDefinitionAsync(database)).Should().Be(fresh);
    }

    private async Task<WebApplication> HostAsync(MigrationScratchDatabase? database) =>
        database is null
            ? await EnforcedDatabaseHost.BuildAsync(_factory.ConnectionString, Ct, modules => modules.Discover = false)
            : await SlugLookupIndexTests.StartAsync(database.ConnectionString);

    /// <summary>The document and the stream that the writes behind one entry leave.</summary>
    private static (Content Entry, object[] Events) NewEntry(
        ContentStatus status, DateTime? publishAt = null, DateTime? unpublishAt = null, DateTime? sensitivityAt = null)
    {
        var id = Guid.NewGuid();
        var at = DateTime.UtcNow;
        var author = Guid.NewGuid();
        var entry = new Content();
        var created = new ContentCreated(
            id, Type, new() { ["Title"] = "hello" }, status, author, null, SensitivityLevel.Public, at);
        entry.Apply(created, at);
        var events = new List<object> { created };
        if (publishAt is not null || unpublishAt is not null)
        {
            var scheduled = new ContentScheduled(id, publishAt, unpublishAt, author, at);
            entry.Apply(scheduled, at);
            events.Add(scheduled);
        }

        if (sensitivityAt is not null)
        {
            var change = new ContentSensitivityScheduled(id, SensitivityLevel.Sensitive, sensitivityAt, author, at);
            entry.Apply(change, at);
            events.Add(change);
        }

        return (entry, events.ToArray());
    }

    private static async Task SeedAsync(
        IDocumentStore store, string tenant, params (Content Entry, object[] Events)[] entries)
    {
        await using var session = store.LightweightSession(tenant);
        if (!await session.Query<ContentTypeDefinition>().AnyAsync(t => t.Name == Type, Ct))
        {
            session.Store(new ContentTypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = Type,
                DisplayName = Type,
                Fields = [new() { Name = "Title", DisplayName = "Title", Type = "string" }],
            });
        }

        foreach (var (entry, events) in entries)
        {
            session.Events.StartStream<Content>(entry.Id, events);
            session.Store(entry);
        }

        await session.SaveChangesAsync(Ct);
    }

    private static async Task<int> SweepAsync(IDocumentStore store, string tenant)
    {
        await using var session = store.LightweightSession(tenant);
        return await ScheduledContentService.SweepTenantAsync(session, DateTime.UtcNow, Ct);
    }

    private static async Task<Content> LoadAsync(
        IDocumentStore store, string tenant, (Content Entry, object[] Events) seeded)
    {
        await using var session = store.QuerySession(tenant);
        return (await session.LoadAsync<Content>(seeded.Entry.Id, Ct))!;
    }

    private static Task<string> MigrationAsync(string file) =>
        File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "migrations", "6.0.0", file), Ct);

    private static async Task<string?> IndexDefinitionAsync(MigrationScratchDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "select indexdef from pg_indexes where schemaname = 'public' "
            + "and indexname = 'mt_doc_contents_idx_scheduled'", connection);
        return await command.ExecuteScalarAsync(Ct) as string;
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

    private static async Task RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
