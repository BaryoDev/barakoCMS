using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Events;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using BarakoCMS.Files;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// POST /api/tenants/{handle}/erase: a tenant goes as one unit and another is untouched (#897). Two
/// tenants are seeded with a row in each kind of place, and the count the walker gives is the proof, in
/// both directions: zero for the erased one, and the same number as before for the other.
/// </summary>
[Collection("Integration2")]
public class TenantEraseTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _seeded = [];

    public TenantEraseTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Counters = "barako_number_counters";

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    private TenantDocumentWalker Walker => _fixture.Services.GetRequiredService<TenantDocumentWalker>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <summary>Removes what a refused or interrupted erase left, and the audit rows of the erases that ran.</summary>
    public async ValueTask DisposeAsync()
    {
        var schema = Store.Options.DatabaseSchemaName;
        foreach (var slug in _seeded)
        {
            await using var shared = Store.LightweightSession();
            shared.DeleteWhere<Tenant>(x => x.Slug == slug);
            shared.DeleteWhere<Role>(x => x.TenantSlug == slug);
            shared.DeleteWhere<ApiKey>(x => x.TenantSlug == slug);
            shared.DeleteWhere<Membership>(x => x.TenantSlug == slug);
            shared.DeleteWhere<AuditEvent>(x => x.TenantSlug == slug || (x.Action == TenantEraser.AuditAction && x.TargetId == slug));
            shared.QueueSqlCommand($"delete from {schema}.{Counters} where tenant_id = ?", slug);
            shared.QueueSqlCommand($"delete from {schema}.mt_events where tenant_id = ?", slug);
            shared.QueueSqlCommand($"delete from {schema}.mt_streams where tenant_id = ?", slug);
            await shared.SaveChangesAsync();
        }
    }

    private static string Name<T>() => typeof(T).FullName!;

    private static string NewHandle() => $"er-{Guid.NewGuid():N}"[..16];

    private Task<HttpClient> PlatformAsync() => _fixture.CreateClientAsync("SuperAdmin");

    /// <summary>The text no row of the erased tenant may leave in the audit.</summary>
    private const string EntryText = "erase-entry-text-7731";

    /// <summary>
    /// A tenant with <paramref name="scale"/> rows in each kind of place: entries, a redirect, events, a
    /// workflow and a run, a connector and its secret, a file and its bytes, a role, a member, a key, an
    /// audit row and a counter. Switched off, since an active tenant is refused.
    /// </summary>
    private async Task<string> SeedAsync(int scale, TenantStatus status = TenantStatus.Suspended)
    {
        var slug = NewHandle();
        _seeded.Add(slug);

        await using (var perTenant = Store.LightweightSession(slug))
        {
            for (var i = 0; i < scale; i++)
            {
                var stream = Guid.NewGuid();
                perTenant.Store(new Content { Id = Guid.NewGuid(), ContentType = $"erase_{i}", Data = new() { ["v"] = EntryText } });
                perTenant.Store(new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{slug}/{i}", ToPath = "/elsewhere" });
                perTenant.Events.StartStream<Content>(stream, new ContentCreated(
                    stream, $"erase_{i}", new Dictionary<string, object> { ["v"] = EntryText },
                    ContentStatus.Draft, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow));

                var workflow = new WorkflowDefinition { Id = Guid.NewGuid(), Name = $"erase-flow-{i}", TriggerContentType = $"erase_{i}", TriggerEvent = "Created" };
                perTenant.Store(workflow);
                perTenant.Store(new WorkflowRun { Id = Guid.NewGuid(), WorkflowDefinitionId = workflow.Id, WorkflowName = workflow.Name, ContentType = $"erase_{i}", TriggerEvent = "Created" });

                var connector = new Connector { Id = Guid.NewGuid(), Name = $"erase-{i}", Slug = $"erase-{i}", BaseUrl = "https://example.invalid", SecretKeys = ["ApiToken"] };
                perTenant.Store(connector);
                perTenant.Store(new ConnectorSecret { Id = Guid.NewGuid(), ConnectorId = connector.Id, Key = "ApiToken", ProtectedValue = "ciphertext" });

                var key = $"private/{Guid.NewGuid():N}.pdf";
                perTenant.Store(new StoredFile { FileName = $"erase-{i}.pdf", StorageKey = key });
                perTenant.Store(new FileBlob { Id = key, Data = [1, 2, 3] });
            }

            await perTenant.SaveChangesAsync(Ct);
        }

        await using var shared = Store.LightweightSession();
        shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, Status = status });
        for (var i = 0; i < scale; i++)
        {
            shared.Store(new Role { Id = Guid.NewGuid(), Name = $"erase-role-{slug}-{i}", TenantSlug = slug });
            shared.Store(new Membership { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), TenantSlug = slug });
            shared.Store(new ApiKey { Name = $"erase-{i}", KeyHash = $"{slug}-{i}-{Guid.NewGuid():N}", TenantSlug = slug });
            shared.Store(new AuditEvent { Action = "erase.seeded", TenantSlug = slug });
            shared.QueueSqlCommand(
                $"insert into {Store.Options.DatabaseSchemaName}.{Counters} (tenant_id, series, period, last_value) values (?, ?, ?, 1)",
                slug, $"erase-{i}", "all");
        }

        await shared.SaveChangesAsync(Ct);
        return slug;
    }

    private async Task<Dictionary<string, long>> CountsAsync(string slug) =>
        (await Walker.CountAsync(slug, Ct)).Counts.ToDictionary(c => c.Name, c => c.Rows);

    /// <summary>What the tenant still holds besides its own row, which an erase removes last.</summary>
    private async Task<long> RowsBesidesTenantAsync(string slug)
    {
        var counted = await Walker.CountAsync(slug, Ct);
        return counted.Counts.Where(c => c.DocumentType != typeof(Tenant)).Sum(c => c.Rows);
    }

    private static readonly string[] Seeded =
    [
        Name<Content>(), Name<UrlRedirect>(), "events", Name<WorkflowDefinition>(), Name<WorkflowRun>(),
        Name<Connector>(), Name<ConnectorSecret>(), Name<StoredFile>(), Name<FileBlob>(), Name<Role>(),
        Name<Membership>(), Name<ApiKey>(), Name<AuditEvent>(), Counters, Name<Tenant>(),
    ];

    private async Task<TenantEraseOutcome> EraseAsync(
        TenantEraser eraser, string slug, TenantEraseLimits? limits = null) =>
        await eraser.EraseAsync(slug, Guid.NewGuid(), "erase-test", limits ?? new TenantEraseLimits(2, 10_000), Ct);

    private TenantEraser NewEraser(Func<string, CancellationToken, Task>? afterBatch = null)
    {
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(_fixture.Services);
        eraser.AfterBatch = afterBatch;
        return eraser;
    }

    private async Task<HttpResponseMessage> PostEraseAsync(HttpClient client, string slug, string? confirm) =>
        await client.PostAsJsonAsync($"/api/tenants/{slug}/erase", new { confirm }, Ct);

    private async Task<AuditEvent[]> ErasedAuditAsync(string slug)
    {
        await using var query = Store.QuerySession();
        return [.. await query.Query<AuditEvent>().Where(a => a.Action == TenantEraser.AuditAction && a.TargetId == slug).ToListAsync(Ct)];
    }

    [Fact]
    public async Task Erasing_a_tenant_leaves_no_row_that_counts_it_and_another_tenant_is_untouched()
    {
        var other = await SeedAsync(2);
        var slug = await SeedAsync(3);
        var otherBefore = await CountsAsync(other);
        var before = await CountsAsync(slug);
        foreach (var source in Seeded)
        {
            before[source].Should().BeGreaterThan(0, $"{source} is seeded, so a zero afterwards means something was removed");
            otherBefore[source].Should().BeGreaterThan(0, $"{source} is seeded for the other tenant");
        }

        var response = await PostEraseAsync(await PlatformAsync(), slug, slug);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("complete").GetBoolean().Should().BeTrue();
        body.GetProperty("deleted").GetProperty(Name<Content>()).GetInt64().Should().Be(3);

        var after = await CountsAsync(slug);
        after.Should().NotBeEmpty();
        after.Where(c => c.Value != 0).Should().BeEmpty("no row carrying the tenant's id or slug is left anywhere the list looks");
        (await CountsAsync(other)).Should().BeEquivalentTo(otherBefore, "another tenant's rows are never touched");
        otherBefore.Values.Sum().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task The_erase_leaves_one_audit_row_in_the_platform_with_counts_and_no_entry_data()
    {
        var slug = await SeedAsync(2);

        (await PostEraseAsync(await PlatformAsync(), slug, slug)).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await ErasedAuditAsync(slug);
        rows.Should().ContainSingle();
        rows[0].TenantSlug.Should().Be(Tenant.DefaultSlug, "the erased tenant's own audit is gone with it");
        var metadata = JsonSerializer.Serialize(rows[0].Metadata);
        metadata.Should().NotContain(EntryText);
        JsonDocument.Parse(metadata).RootElement.GetProperty("counts").GetProperty(Name<Content>()).GetInt64().Should().Be(2);
    }

    [Fact]
    public async Task The_default_tenant_is_refused()
    {
        var response = await PostEraseAsync(await PlatformAsync(), Tenant.DefaultSlug, Tenant.DefaultSlug);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("default tenant");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("another-tenant")]
    public async Task A_missing_or_different_confirmation_is_refused_and_nothing_is_removed(string? confirm)
    {
        var slug = await SeedAsync(1);

        var response = await PostEraseAsync(await PlatformAsync(), slug, confirm);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RowsBesidesTenantAsync(slug)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_tenant_that_is_not_switched_off_is_refused_and_nothing_is_removed()
    {
        var slug = await SeedAsync(1, TenantStatus.Active);

        var response = await PostEraseAsync(await PlatformAsync(), slug, slug);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("Suspended or Archived");
        (await RowsBesidesTenantAsync(slug)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task An_archived_tenant_is_erased()
    {
        var slug = await SeedAsync(1, TenantStatus.Archived);

        (await PostEraseAsync(await PlatformAsync(), slug, slug)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_handle_nobody_registered_is_a_404()
    {
        var slug = NewHandle();
        (await PostEraseAsync(await PlatformAsync(), slug, slug)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_caller_without_manage_tenants_in_their_own_roles_is_refused_and_nothing_is_removed()
    {
        var slug = await SeedAsync(1);

        var admin = await _fixture.CreateClientAsync("Admin");
        (await PostEraseAsync(admin, slug, slug)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "Admin does not hold manage_tenants");

        // SuperAdmin only through a membership in the tenant, which the gate accepts and the platform check does not.
        var member = await MemberOnlySuperAdminAsync(slug);
        (await PostEraseAsync(member, slug, slug)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await RowsBesidesTenantAsync(slug)).Should().BeGreaterThan(0);
    }

    private async Task<HttpClient> MemberOnlySuperAdminAsync(string slug)
    {
        var userId = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            session.Store(new User { Id = userId, Username = $"er-{userId:n}"[..14], Email = $"er-{userId:n}@example.com", RoleIds = [] });
            session.Store(new Membership
            {
                Id = Guid.NewGuid(), UserId = userId, TenantSlug = slug,
                Status = MembershipStatus.Active, RoleIds = [SystemRoles.SuperAdminRoleId],
            });
            await session.SaveChangesAsync(Ct);
        }

        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _fixture.CreateToken(["SuperAdmin"], userId.ToString(), new Dictionary<string, string> { ["tenant"] = slug }));
        client.DefaultRequestHeaders.Add("X-Tenant", slug);
        return client;
    }

    [Fact]
    public async Task A_table_the_list_cannot_speak_for_stops_the_erase_and_is_named()
    {
        var slug = await SeedAsync(1);
        var services = _fixture.Services;

        var skipped = new TenantDocumentWalker(
            Store, services.GetRequiredService<TenantDocumentCatalog>(),
            services.GetRequiredService<barakoCMS.Modules.ModuleCatalogue>(), new SkippedModuleLibraries(["probe-library"]));
        var undeclared = new TenantDocumentWalker(
            Store, new TenantDocumentCatalog(),
            services.GetRequiredService<barakoCMS.Modules.ModuleCatalogue>(), new SkippedModuleLibraries([]));
        var wolverine = new TenantDocumentCatalog();
        CoreTenantDocuments.Declare(wolverine, jobsOnWolverine: true);

        var withWolverine = new TenantDocumentWalker(
            Store, wolverine, services.GetRequiredService<barakoCMS.Modules.ModuleCatalogue>(), new SkippedModuleLibraries([]));

        var byLibrary = await EraseWithAsync(skipped, slug);
        byLibrary.Kind.Should().Be(TenantEraseKind.Refused);
        byLibrary.Names.Should().Contain("skipped library probe-library");

        var byDocument = await EraseWithAsync(undeclared, slug);
        byDocument.Kind.Should().Be(TenantEraseKind.Refused);
        byDocument.Names.Should().Contain(n => n.StartsWith("undeclared document "));

        var byStore = await EraseWithAsync(withWolverine, slug);
        byStore.Kind.Should().Be(TenantEraseKind.Refused);
        byStore.Names.Should().Contain(n => n.StartsWith("uncounted store wolverine_incoming_envelopes"));

        (await RowsBesidesTenantAsync(slug)).Should().BeGreaterThan(0, "a refusal removes nothing");
    }

    private async Task<TenantEraseOutcome> EraseWithAsync(TenantDocumentWalker walker, string slug)
    {
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(_fixture.Services, walker);
        return await EraseAsync(eraser, slug);
    }

    [Fact]
    public async Task A_second_erase_of_the_same_tenant_waits_out_the_first()
    {
        var slug = await SeedAsync(1);
        var client = await PlatformAsync();

        await using (var held = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(slug), Ct))
        {
            held.Should().NotBeNull();
            var response = await PostEraseAsync(client, slug, slug);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("Another erase");
            (await RowsBesidesTenantAsync(slug)).Should().BeGreaterThan(0);
        }

        (await PostEraseAsync(client, slug, slug)).StatusCode.Should().Be(HttpStatusCode.OK, "the lock is free once the first erase is done");
    }

    [Fact]
    public async Task An_erase_that_failed_halfway_is_finished_by_calling_again_and_counts_what_both_calls_removed()
    {
        var slug = await SeedAsync(3);
        var batches = 0;
        var failing = NewEraser((tenant, _) => tenant == slug && ++batches == 2
            ? throw new IOException("simulated failure after the second batch")
            : Task.CompletedTask);

        var act = () => EraseAsync(failing, slug);

        await act.Should().ThrowAsync<IOException>();
        var stored = await TenantProfileSeed.StoredAsync(_fixture, slug, Ct);
        stored.Erasure.Should().NotBeNull("the record of how far it got is kept on the tenant's row");
        stored.Erasure!.Deleted.Values.Sum().Should().BeGreaterThan(0);
        (await RowsBesidesTenantAsync(slug)).Should().BeGreaterThan(0, "the failure came before the end");

        var again = await PostEraseAsync(await PlatformAsync(), slug, slug);

        again.StatusCode.Should().Be(HttpStatusCode.OK, await again.Content.ReadAsStringAsync(Ct));
        (await CountsAsync(slug)).Where(c => c.Value != 0).Should().BeEmpty();
        var audit = JsonSerializer.Serialize((await ErasedAuditAsync(slug)).Single().Metadata);
        JsonDocument.Parse(audit).RootElement.GetProperty("counts").GetProperty(Name<Content>()).GetInt64()
            .Should().Be(3, "the audit adds up what the first call removed and what the second did");
    }

    [Fact]
    public async Task An_erase_that_hits_its_limit_stops_with_what_is_left_and_the_next_call_finishes_it()
    {
        var slug = await SeedAsync(3);
        var eraser = NewEraser();

        var first = await EraseAsync(eraser, slug, new TenantEraseLimits(2, 5));

        first.Kind.Should().Be(TenantEraseKind.Partial);
        first.Names.Should().NotBeEmpty();
        first.Deleted.Values.Sum().Should().Be(5);
        (await RowsBesidesTenantAsync(slug)).Should().BeGreaterThan(0);
        (await ErasedAuditAsync(slug)).Should().BeEmpty("the audit row comes with the last commit");

        var last = await EraseAsync(eraser, slug);

        last.Kind.Should().Be(TenantEraseKind.Erased);
        (await CountsAsync(slug)).Where(c => c.Value != 0).Should().BeEmpty();
    }

    [Fact]
    public async Task A_tenant_being_erased_cannot_be_saved_back_on()
    {
        var slug = await SeedAsync(2);
        var failing = NewEraser((tenant, _) => tenant == slug ? throw new IOException("simulated") : Task.CompletedTask);
        await ((Func<Task>)(() => EraseAsync(failing, slug))).Should().ThrowAsync<IOException>();

        var response = await (await PlatformAsync()).PutAsJsonAsync($"/api/tenants/{slug}", new { name = slug, status = "Active" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TenantProfileSeed.StoredAsync(_fixture, slug, Ct)).Status.Should().Be(TenantStatus.Suspended);
    }
}
