using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Events;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Caching;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Erasure;
using barakoCMS.Infrastructure.Filters;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.Files;
using BarakoCMS.FeatureFlags;
using FluentAssertions;
using JasperFx.Events.Daemon;
using Marten;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// POST /api/tenants/{handle}/erase: a tenant goes as one unit and another is untouched. Two
/// tenants are seeded with a row in each kind of place, and the count the walker gives is the proof, in
/// both directions: zero for the erased one (its tombstone apart), and the same number as before for the
/// other. The other tenant's handle opens with the erased one's, so a prefix match shows.
/// </summary>
[Collection("Integration1")]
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
            shared.DeleteWhere<TenantDomain>(x => x.TenantSlug == slug);
            shared.DeleteWhere<TenantSettings>(x => x.TenantSlug == slug);
            shared.DeleteWhere<IdempotencyRecord>(x => x.Key.StartsWith(IdempotencyKeyScope.TenantPrefix(slug)));
            shared.DeleteWhere<DeadLetterEvent>(x => x.TenantId == TenantScopes.TenantIdFor(slug));
            shared.QueueSqlCommand($"delete from {schema}.mt_event_projection_floors where tenant_id = ?", slug);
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
    private async Task<string> SeedAsync(int scale, TenantStatus status = TenantStatus.Suspended, string? handle = null)
    {
        var slug = handle ?? NewHandle();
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
                perTenant.Store(new barakoCMS.Features.Config.TestCases.ConfigTestCase { Id = Guid.NewGuid(), Key = $"erase-case-{i}" });
                perTenant.Store(new barakoCMS.Features.Tenants.Exports.TenantExportJob
                {
                    Id = Guid.NewGuid(), State = barakoCMS.Features.Tenants.Exports.TenantExportState.Completed, FinishedAt = DateTimeOffset.UtcNow,
                });
                perTenant.Store(new barakoCMS.Features.Tenants.Imports.TenantImportJob
                {
                    Id = Guid.NewGuid(), State = barakoCMS.Features.Tenants.Imports.TenantImportState.Completed, FinishedAt = DateTimeOffset.UtcNow,
                });
            }

            if (scale > 0)
            {
                // One record and one file per tenant, whatever the scale: both have one fixed id, and the record is version checked.
                perTenant.Store(new barakoCMS.Features.Config.Packages.TenantPackage { Name = "erase-package", Version = "1.0.0", Hash = new string('a', 64) });
                perTenant.Store(new barakoCMS.Features.Config.Packages.TenantPackageFile { Json = "{\"package\":{\"name\":\"erase-package\"}}", Sha256 = new string('a', 64) });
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
            shared.Store(new IdempotencyRecord { Key = $"{IdempotencyKeyScope.TenantPrefix(slug)}anon-{i}" });
            shared.Store(TenantDomain.Claim($"{slug}-{i}.erase.test", slug));
            shared.Store(new PasskeyCredential { CredentialId = $"{slug}-{i}-{Guid.NewGuid():N}", PublicKey = "k", UserId = Guid.NewGuid(), TenantSlug = slug, Name = "erase" });
            shared.Store(new PasskeyChallenge { Id = $"{slug}-{i}-{Guid.NewGuid():N}", Purpose = PasskeyChallenge.SignInPurpose, TenantSlug = slug, OptionsJson = "{}", ExpiresAt = DateTime.UtcNow.AddMinutes(5) });
            shared.Store(new DeadLetterEvent
            {
                Id = Guid.NewGuid(), ProjectionName = "erase", ShardName = "all", Timestamp = DateTimeOffset.UtcNow,
                ExceptionMessage = "seeded", ExceptionType = "Seeded", EventSequence = 1, TenantId = TenantScopes.TenantIdFor(slug),
            });
            shared.QueueSqlCommand(
                $"insert into {Store.Options.DatabaseSchemaName}.{Counters} (tenant_id, series, period, last_value) values (?, ?, ?, 1)",
                slug, $"erase-{i}", "all");
            shared.QueueSqlCommand(
                $"insert into {Store.Options.DatabaseSchemaName}.mt_event_projection_floors (name, tenant_id, floor) values (?, ?, 1)",
                $"erase-{i}", slug);
        }

        if (scale > 0)
        {
            shared.Store(new TenantSettings { Id = TenantSettings.IdForTenant(slug), TenantSlug = slug });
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
        Name<IdempotencyRecord>(), Name<DeadLetterEvent>(), Name<TenantDomain>(), Name<TenantSettings>(),
        Name<PasskeyCredential>(), Name<PasskeyChallenge>(), Name<barakoCMS.Features.Config.Packages.TenantPackage>(),
        Name<barakoCMS.Features.Config.Packages.TenantPackageFile>(),
        Name<barakoCMS.Features.Tenants.Exports.TenantExportJob>(), Name<barakoCMS.Features.Tenants.Imports.TenantImportJob>(),
        Name<barakoCMS.Features.Config.TestCases.ConfigTestCase>(),
    ];

    /// <summary>The event store tables the list does not count by name, read by raw SQL: a stream and a projection floor per tenant.</summary>
    private static readonly string[] RawTables = ["mt_events", "mt_streams", "mt_event_projection_floors"];

    private async Task<Dictionary<string, long>> RawCountsAsync(string slug)
    {
        var schema = Store.Options.DatabaseSchemaName;
        await using var query = Store.QuerySession();
        var counts = new Dictionary<string, long>();
        foreach (var table in RawTables)
        {
            counts[table] = (await query.QueryAsync<long>($"select count(*) from {schema}.{table} where tenant_id = ?", Ct, slug)).Single();
        }

        return counts;
    }

    private async Task<Tenant> StoredAsync(string slug) => await TenantProfileSeed.StoredAsync(_fixture, slug, Ct);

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
        var slug = NewHandle();
        var other = await SeedAsync(2, handle: $"{slug}-2");
        await SeedAsync(3, handle: slug);
        var otherBefore = await CountsAsync(other);
        var otherRawBefore = await RawCountsAsync(other);
        var before = await CountsAsync(slug);
        var rawBefore = await RawCountsAsync(slug);
        foreach (var source in Seeded)
        {
            before[source].Should().BeGreaterThan(0, $"{source} is seeded, so a zero afterwards means something was removed");
            otherBefore[source].Should().BeGreaterThan(0, $"{source} is seeded for the other tenant");
        }

        foreach (var table in RawTables)
        {
            rawBefore[table].Should().BeGreaterThan(0, $"{table} holds the tenant's rows before the erase");
            otherRawBefore[table].Should().BeGreaterThan(0, $"{table} holds the other tenant's rows");
        }

        var response = await PostEraseAsync(await PlatformAsync(), slug, slug);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("complete").GetBoolean().Should().BeTrue();
        body.GetProperty("deleted").GetProperty(Name<Content>()).GetInt64().Should().Be(3);

        var after = await CountsAsync(slug);
        after.Should().NotBeEmpty();
        after.Where(c => c.Key != Name<Tenant>() && c.Value != 0).Should().BeEmpty("no row carrying the tenant's id or slug is left anywhere the list looks");
        after[Name<Tenant>()].Should().Be(1, "the tenant's own row is the one kept, as a tombstone");
        (await RawCountsAsync(slug)).Values.Should().OnlyContain(n => n == 0, "no event, stream or projection floor is left");
        (await CountsAsync(other)).Should().BeEquivalentTo(otherBefore, "another tenant's rows are never touched, a handle that opens with this one included");
        (await RawCountsAsync(other)).Should().BeEquivalentTo(otherRawBefore);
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
    public async Task The_tombstone_holds_the_slug_the_status_and_the_counts_and_nothing_else()
    {
        var slug = await SeedAsync(2);
        await using (var edit = Store.LightweightSession())
        {
            var row = await TenantProfileSeed.StoredAsync(_fixture, slug, Ct);
            row.Name = "A name that is not kept";
            row.Domains = [$"{slug}.erase.test"];
            row.AccountId = Guid.NewGuid();
            edit.Store(row);
            await edit.SaveChangesAsync(Ct);
        }

        (await PostEraseAsync(await PlatformAsync(), slug, slug)).StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = await StoredAsync(slug);
        stored.Status.Should().Be(TenantStatus.Erased);
        stored.Name.Should().BeEmpty();
        stored.Domains.Should().BeEmpty();
        stored.AccountId.Should().BeNull();
        stored.Erasure.Should().NotBeNull();
        stored.Erasure!.CompletedAt.Should().NotBeNull();
        stored.Erasure.Deleted[Name<Content>()].Should().Be(2);
    }

    [Fact]
    public async Task Every_request_to_an_erased_slug_is_refused_in_both_tenancy_modes()
    {
        var slug = await SeedAsync(1);
        (await PostEraseAsync(await PlatformAsync(), slug, slug)).StatusCode.Should().Be(HttpStatusCode.OK);

        MultiTenancyHost.For(_fixture).Services.GetRequiredService<ITenantDomainSource>().Invalidate();
        foreach (var client in new[] { MultiTenancyHost.For(_fixture).CreateClient(), _fixture.CreateClient() })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/contents");
            request.Headers.Add(TenantResolutionMiddleware.TenantHeader, slug);
            (await client.SendAsync(request, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task A_tenant_made_with_an_erased_handle_replaces_the_tombstone()
    {
        var slug = await SeedAsync(1);
        var client = await PlatformAsync();
        (await PostEraseAsync(client, slug, slug)).StatusCode.Should().Be(HttpStatusCode.OK);

        var made = await client.PostAsJsonAsync("/api/tenants", new { handle = slug, name = "Back again" }, Ct);

        made.StatusCode.Should().Be(HttpStatusCode.OK, await made.Content.ReadAsStringAsync(Ct));
        var stored = await StoredAsync(slug);
        stored.Status.Should().Be(TenantStatus.Active);
        stored.Erasure.Should().BeNull("a new tenant is not a tombstone");
        stored.Name.Should().Be("Back again");
    }

    [Fact]
    public async Task An_erase_of_a_tombstone_sweeps_what_a_late_write_left()
    {
        var slug = await SeedAsync(1);
        var eraser = NewEraser();
        (await EraseAsync(eraser, slug)).Kind.Should().Be(TenantEraseKind.Erased);
        await using (var late = Store.LightweightSession(slug))
        {
            late.Store(new Content { Id = Guid.NewGuid(), ContentType = "late", Data = new() { ["v"] = EntryText } });
            await late.SaveChangesAsync(Ct);
        }

        (await RowsBesidesTenantAsync(slug)).Should().Be(1, "the late write is there");

        var again = await EraseAsync(eraser, slug);

        again.Kind.Should().Be(TenantEraseKind.Erased);
        (await RowsBesidesTenantAsync(slug)).Should().Be(0);
        (await StoredAsync(slug)).Status.Should().Be(TenantStatus.Erased);
        (await ErasedAuditAsync(slug)).Should().HaveCount(2, "each erase is its own audit row");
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

        // SuperAdmin only through a membership, which the gate accepts and the platform check does not. The caller is
        // signed in to a tenant that is Active, so the paused-tenant check does not answer first and only the handler can refuse.
        var home = await SeedAsync(0, TenantStatus.Active);
        var member = await MemberOnlySuperAdminAsync(home);
        var refused = await PostEraseAsync(member, slug, slug);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain(PlatformScope.DeploymentWideMessage);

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
        var finished = await CountsAsync(slug);
        finished.Should().NotBeEmpty();
        finished.Where(c => c.Key != Name<Tenant>() && c.Value != 0).Should().BeEmpty();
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
        var finished = await CountsAsync(slug);
        finished.Should().NotBeEmpty();
        finished.Where(c => c.Key != Name<Tenant>() && c.Value != 0).Should().BeEmpty();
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

    [Fact]
    public async Task Erasure_mode_None_refuses_the_erase_and_says_why()
    {
        var slug = await SeedAsync(1);
        var none = new ErasureOptions { Mode = ErasureMode.None, AcknowledgeNoErasure = true };
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(_fixture.Services, none);

        var outcome = await EraseAsync(eraser, slug);

        outcome.Kind.Should().Be(TenantEraseKind.Refused);
        outcome.Message.Should().Contain("Erasure:Mode=None");
        (await RowsBesidesTenantAsync(slug)).Should().BeGreaterThan(0, "a refusal removes nothing");
        (await StoredAsync(slug)).Erasure.Should().BeNull("the refusal came before the erase began");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_route_that_is_upper_case_is_refused_whatever_the_confirmation_says(bool confirmUpper)
    {
        var slug = await SeedAsync(1);
        var route = slug.ToUpperInvariant();

        var response = await (await PlatformAsync()).PostAsJsonAsync(
            $"/api/tenants/{route}/erase", new { confirm = confirmUpper ? route : slug }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RowsBesidesTenantAsync(slug)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_background_pass_lists_no_tenant_whose_erase_has_started_or_finished()
    {
        var started = await SeedAsync(2);
        var finished = await SeedAsync(1);
        var untouched = await SeedAsync(1);
        var configuration = _fixture.Services.GetRequiredService<IConfiguration>();

        async Task<IReadOnlyList<string>> ListedAsync() =>
            await TenantPartitions.ListAsync(Store, configuration, WorkflowRunner.PartitionsWithWorkSql, Ct);

        var before = await ListedAsync();
        before.Should().Contain([started, finished, untouched], "each has a run waiting, so the control shows the list reads them");

        var failing = NewEraser((tenant, _) => tenant == started ? throw new IOException("simulated") : Task.CompletedTask);
        await ((Func<Task>)(() => EraseAsync(failing, started))).Should().ThrowAsync<IOException>();
        (await EraseAsync(NewEraser(), finished)).Kind.Should().Be(TenantEraseKind.Erased);

        var after = await ListedAsync();
        after.Should().NotContain([started, finished], "an erase has started on one and finished on the other");
        after.Should().Contain(untouched);
        var registry = await TenantPartitions.FromRegistryAsync(Store, Ct);
        registry.Should().NotContain([started, finished]);
        registry.Should().Contain(untouched);
    }

    [Fact]
    public async Task A_save_of_the_tenant_waits_out_the_erase_and_is_refused_while_it_runs()
    {
        var slug = await SeedAsync(1);

        await using var held = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(slug), Ct);
        held.Should().NotBeNull();
        var response = await (await PlatformAsync()).PutAsJsonAsync($"/api/tenants/{slug}", new { name = slug, status = "Active" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("erase of this tenant is running");
        (await StoredAsync(slug)).Status.Should().Be(TenantStatus.Suspended);
    }

    [Fact]
    public async Task A_save_cannot_set_the_erased_status_and_an_erased_tenant_is_not_found_by_a_save()
    {
        var slug = await SeedAsync(1);
        var client = await PlatformAsync();

        var set = await client.PutAsJsonAsync($"/api/tenants/{slug}", new { name = slug, status = "Erased" }, Ct);
        set.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await PostEraseAsync(client, slug, slug)).StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await client.PutAsJsonAsync($"/api/tenants/{slug}", new { name = slug, status = "Active" }, Ct);
        saved.StatusCode.Should().Be(HttpStatusCode.NotFound, "a tombstone is not a tenant any more");
        (await StoredAsync(slug)).Status.Should().Be(TenantStatus.Erased);
    }

    [Fact]
    public async Task A_tenant_a_racing_write_switched_back_on_is_switched_off_again_and_the_erase_goes_on()
    {
        var slug = await SeedAsync(2);
        var failing = NewEraser((tenant, _) => tenant == slug ? throw new IOException("simulated") : Task.CompletedTask);
        await ((Func<Task>)(() => EraseAsync(failing, slug))).Should().ThrowAsync<IOException>();

        await using (var racing = Store.LightweightSession())
        {
            var row = await StoredAsync(slug);
            row.Status = TenantStatus.Active;
            racing.Store(row);
            await racing.SaveChangesAsync(Ct);
        }

        TenantStatus? seenAtFirstBatch = null;
        var resuming = NewEraser(async (tenant, token) =>
        {
            if (tenant == slug && seenAtFirstBatch is null)
            {
                seenAtFirstBatch = (await StoredAsync(slug)).Status;
            }
        });

        var outcome = await EraseAsync(resuming, slug);

        outcome.Kind.Should().Be(TenantEraseKind.Erased, "an erase that has started is not refused for the status a racing write left");
        seenAtFirstBatch.Should().Be(TenantStatus.Suspended, "it was switched off before another row went");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SpyFiles> Files = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Func<Task<int>>> Probes = new();
    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>? _hooked;

    /// <summary>A host whose file store and extra erase cleanup are the ones a test registered for its tenant.</summary>
    private TenantEraser HookedEraser()
    {
        _hooked ??= _fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddScoped<IFileStore>(sp =>
                Files.TryGetValue(sp.GetRequiredService<TenantContext>().Slug, out var spy) ? spy : new NoFileStore());
            services.AddScoped<ITenantEraseCleanup>(sp => new ProbeCleanup(sp.GetRequiredService<TenantContext>().Slug));
        }));
        return ActivatorUtilities.CreateInstance<TenantEraser>(_hooked.Services);
    }

    private sealed class SpyFiles(bool canErase, Func<int, IReadOnlyCollection<Guid>, FileEraseResult> erase) : IFileStore
    {
        public List<(int Size, Guid[] Skip)> Calls { get; } = [];

        public bool CanEraseAll => canErase;

        public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<StoredFileInfo?>(null);

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);

        public Task<FileEraseResult> EraseAllAsync(int batchSize, IReadOnlyCollection<Guid> skip, CancellationToken cancellationToken = default)
        {
            Calls.Add((batchSize, [.. skip]));
            return Task.FromResult(erase(batchSize, skip));
        }
    }

    private sealed class ProbeCleanup(string slug) : ITenantEraseCleanup
    {
        public string Name => "probe cleanup";

        public Task<int> CleanUpAsync(string tenantSlug, int batchSize, CancellationToken cancellationToken) =>
            Probes.TryGetValue(slug, out var run) ? run() : Task.FromResult(0);
    }

    [Fact]
    public async Task A_file_that_cannot_be_removed_is_reported_and_keeps_its_record_until_a_later_call_removes_it()
    {
        var slug = await SeedAsync(2);
        var stuck = Guid.NewGuid();
        var failing = true;
        var spy = Files[slug] = new SpyFiles(true, (_, skip) => failing && !skip.Contains(stuck) ? new FileEraseResult(0, [stuck]) : new FileEraseResult(0, []));
        var eraser = HookedEraser();

        var first = await EraseAsync(eraser, slug, new TenantEraseLimits(7, 10_000));

        first.Kind.Should().Be(TenantEraseKind.Partial);
        first.FailedFiles.Should().Equal(stuck);
        first.Names.Should().Contain("files");
        spy.Calls.Should().HaveCountGreaterThanOrEqualTo(2);
        spy.Calls[0].Size.Should().Be(7, "the batch is the configured size");
        spy.Calls[0].Skip.Should().BeEmpty("nothing is skipped at first");
        spy.Calls[1].Skip.Should().Equal([stuck], "the failed id is passed back so the call goes on past it");
        var held = await CountsAsync(slug);
        held[Name<Content>()].Should().Be(0, "the other tables went");
        held[Name<StoredFile>()].Should().BeGreaterThan(0, "the file records stay while a file's bytes may be there");
        held[Name<FileBlob>()].Should().BeGreaterThan(0);
        (await StoredAsync(slug)).Erasure!.CompletedAt.Should().BeNull();

        failing = false;
        var second = await EraseAsync(eraser, slug);

        second.Kind.Should().Be(TenantEraseKind.Erased);
        second.FailedFiles.Should().BeEmpty();
        (await RowsBesidesTenantAsync(slug)).Should().Be(0, "once no file failed, the rows no file named are swept");
    }

    [Fact]
    public async Task A_file_store_that_cannot_erase_refuses_the_erase_before_anything_is_deleted()
    {
        var slug = await SeedAsync(1);
        Files[slug] = new SpyFiles(false, (_, _) => new FileEraseResult(0, []));

        var outcome = await EraseAsync(HookedEraser(), slug);

        outcome.Kind.Should().Be(TenantEraseKind.Refused);
        outcome.Names.Should().Contain(n => n.Contains("does not implement EraseAllAsync"));
        (await CountsAsync(slug))[Name<Content>()].Should().BeGreaterThan(0);
        Files[slug].Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_module_cleanup_is_called_after_the_rows_and_its_count_is_kept()
    {
        var slug = await SeedAsync(1);
        var left = 2;
        Probes[slug] = () => Task.FromResult(left > 0 ? left-- : 0);

        var outcome = await EraseAsync(HookedEraser(), slug, new TenantEraseLimits(1, 10_000));

        outcome.Kind.Should().Be(TenantEraseKind.Erased);
        outcome.Deleted["probe cleanup"].Should().Be(3, "it was asked until it answered zero: two, then one");
    }

    [Fact]
    public async Task A_lock_lost_before_the_last_commit_is_refused_and_leaves_the_tenant_to_a_later_call()
    {
        var slug = await SeedAsync(1);
        var kill = true;
        Probes[slug] = async () =>
        {
            if (kill)
            {
                await KillLeaseAsync(slug);
            }

            return 0;
        };
        var eraser = HookedEraser();

        var lost = await EraseAsync(eraser, slug);

        lost.Kind.Should().Be(TenantEraseKind.Refused);
        lost.Message.Should().Contain("lost its lock");
        (await StoredAsync(slug)).Status.Should().Be(TenantStatus.Suspended, "no tombstone was written without the lock");
        (await ErasedAuditAsync(slug)).Should().BeEmpty();

        kill = false;
        (await EraseAsync(eraser, slug)).Kind.Should().Be(TenantEraseKind.Erased);
        (await ErasedAuditAsync(slug)).Should().ContainSingle();
    }

    private async Task KillLeaseAsync(string slug)
    {
        await using var connection = Store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        const string holders = "select pid from pg_locks where locktype = 'advisory' and granted and ((classid::bigint << 32) | objid::bigint) = @key";
        await using (var kill = connection.CreateCommand())
        {
            kill.CommandText = $"select pg_terminate_backend(pid) from ({holders}) as held";
            kill.Parameters.AddWithValue("key", TenantEraser.LockKey(slug));
            await kill.ExecuteNonQueryAsync(Ct);
        }

        for (var i = 0; i < 50; i++)
        {
            await using var check = connection.CreateCommand();
            check.CommandText = $"select count(*) from ({holders}) as held";
            check.Parameters.AddWithValue("key", TenantEraser.LockKey(slug));
            if (Convert.ToInt64(await check.ExecuteScalarAsync(Ct)) == 0)
            {
                return;
            }

            await Task.Delay(100, Ct);
        }
    }

    [Fact]
    public async Task A_feature_flag_loses_the_erased_slug_and_one_that_listed_only_it_is_switched_off()
    {
        var slug = await SeedAsync(1);
        var other = NewHandle();
        var keys = new[] { $"erase-a-{Guid.NewGuid():N}", $"erase-b-{Guid.NewGuid():N}", $"erase-c-{Guid.NewGuid():N}" };
        await using (var seed = Store.LightweightSession())
        {
            seed.Store(new FeatureFlag { Key = keys[0], Enabled = true, TenantSlugs = [slug, other] });
            seed.Store(new FeatureFlag { Key = keys[1], Enabled = true, TenantSlugs = [slug] });
            seed.Store(new FeatureFlag { Key = keys[2], Enabled = true, TenantSlugs = [other] });
            await seed.SaveChangesAsync(Ct);
        }

        try
        {
            var outcome = await EraseAsync(NewEraser(), slug);

            outcome.Kind.Should().Be(TenantEraseKind.Erased);
            outcome.Deleted["feature flag tenant lists"].Should().Be(2);
            await using var query = Store.QuerySession();
            var flags = (await query.Query<FeatureFlag>().Where(f => keys.Contains(f.Key)).ToListAsync(Ct)).ToDictionary(f => f.Key);
            flags[keys[0]].TenantSlugs.Should().Equal(other);
            flags[keys[0]].Enabled.Should().BeTrue();
            flags[keys[1]].TenantSlugs.Should().BeEmpty();
            flags[keys[1]].Enabled.Should().BeFalse("an empty list means every tenant, so a flag that applied to nobody else is switched off");
            flags[keys[2]].TenantSlugs.Should().Equal(other);
        }
        finally
        {
            await using var cleanup = Store.LightweightSession();
            cleanup.DeleteWhere<FeatureFlag>(f => keys.Contains(f.Key));
            await cleanup.SaveChangesAsync(Ct);
        }
    }

    [Fact]
    public async Task People_whose_only_membership_was_the_tenant_are_counted_and_keep_their_user_row()
    {
        var slug = await SeedAsync(0);
        var other = await SeedAsync(0);
        var alone = Guid.NewGuid();
        var shared = Guid.NewGuid();
        await using (var people = Store.LightweightSession())
        {
            foreach (var id in new[] { alone, shared })
            {
                people.Store(new User { Id = id, Username = $"er-{id:n}"[..14], Email = $"er-{id:n}@example.com", RoleIds = [] });
            }

            people.Store(new Membership { Id = Guid.NewGuid(), UserId = alone, TenantSlug = slug });
            people.Store(new Membership { Id = Guid.NewGuid(), UserId = shared, TenantSlug = slug });
            people.Store(new Membership { Id = Guid.NewGuid(), UserId = shared, TenantSlug = other });
            await people.SaveChangesAsync(Ct);
        }

        var response = await PostEraseAsync(await PlatformAsync(), slug, slug);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("peopleKept").GetInt64().Should().Be(1);
        await using var query = Store.QuerySession();
        (await query.Query<User>().Where(u => u.Id == alone || u.Id == shared).CountAsync(Ct)).Should().Be(2, "a person is not a tenant's data");
        (await query.Query<Membership>().Where(m => m.TenantSlug == other).CountAsync(Ct)).Should().Be(1);
        await using var cleanup = Store.LightweightSession();
        cleanup.DeleteWhere<User>(u => u.Id == alone || u.Id == shared);
        await cleanup.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task One_whole_tenant_purge_goes_to_the_CDN_before_its_settings_are_erased()
    {
        var host = CdnPurgeTestHost.For(_fixture, nameof(TenantEraseTests));
        var slug = await SeedAsync(1);
        var zone = CdnPurgeTestHost.NewZone();
        await host.EnableAsync(slug, zone);
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(host.Factory.Services);

        var outcome = await EraseAsync(eraser, slug);

        outcome.Kind.Should().Be(TenantEraseKind.Erased);
        outcome.Warnings.Should().BeEmpty();
        var calls = host.StandIn.CallsFor(zone);
        calls.Should().ContainSingle();
        calls[0].Tags.Should().Equal(DeliveryCache.TenantTag(slug));
        (await CountsAsync(slug))[Name<CdnPurgeSettings>()].Should().Be(0, "the settings that said how to purge are gone");
    }

    [Fact]
    public async Task A_CDN_that_refuses_the_purge_is_a_warning_and_the_erase_still_finishes()
    {
        var host = CdnPurgeTestHost.For(_fixture, nameof(TenantEraseTests));
        var slug = await SeedAsync(1);
        var zone = CdnPurgeTestHost.NewZone();
        host.StandIn.AnswerWith(zone, 500);
        await host.EnableAsync(slug, zone);
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(host.Factory.Services);

        var outcome = await EraseAsync(eraser, slug);

        outcome.Kind.Should().Be(TenantEraseKind.Erased);
        outcome.Warnings.Should().ContainSingle().Which.Should().Contain("CDN purge");
    }

    [Fact]
    public async Task A_second_audit_record_under_the_same_id_leaves_the_first_row_unchanged_and_writes_nothing()
    {
        var slug = NewHandle();
        _seeded.Add(slug);
        var id = Guid.NewGuid();

        await using (var first = Store.LightweightSession())
        {
            (await AuditLog.RecordOnceAsync(first, id, slug, "erase.once", null, "first", metadata: new() { ["n"] = 1 }, ct: Ct))
                .Should().BeTrue();
            await first.SaveChangesAsync(Ct);
        }

        AuditEvent? before;
        await using (var read = Store.QuerySession())
        {
            before = await read.LoadAsync<AuditEvent>(id, Ct);
        }

        before.Should().NotBeNull();
        await using (var second = Store.LightweightSession())
        {
            (await AuditLog.RecordOnceAsync(second, id, slug, "erase.twice", null, "second", metadata: new() { ["n"] = 2 }, ct: Ct))
                .Should().BeFalse("an entry with the id is there, so nothing is written");
            await second.SaveChangesAsync(Ct);
        }

        await using var query = Store.QuerySession();
        var after = await query.LoadAsync<AuditEvent>(id, Ct);
        after!.Action.Should().Be("erase.once");
        after.Hash.Should().Be(before!.Hash);
        after.PrevHash.Should().Be(before.PrevHash);
        after.ActorUsername.Should().Be("first");
        (await query.Query<AuditEvent>().Where(e => e.TenantSlug == slug).CountAsync(Ct)).Should().Be(1);
    }

    [Fact]
    public async Task A_tombstone_is_not_in_the_tenant_list_and_every_per_tenant_admin_route_answers_404()
    {
        var slug = await SeedAsync(1);
        var client = await PlatformAsync();
        var before = await ListedAsync(client);
        before.Slugs.Should().Contain(slug, "the control: the list reads the tenant before it is erased");

        (await PostEraseAsync(client, slug, slug)).StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await ListedAsync(client);
        after.Slugs.Should().NotContain(slug);
        after.Total.Should().Be(before.Total - 1, "no count over tenants includes the tombstone");
        (await StoredAsync(slug)).Status.Should().Be(TenantStatus.Erased, "the row is still there for the erase and the request refusal");

        (await client.GetAsync($"/api/tenants/{slug}/public", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/tenants/{slug}/export", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PutAsJsonAsync($"/api/tenants/{slug}", new { name = slug }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync($"/api/tenants/{slug}/domains/{slug}.erase.test/verify", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // Every page, not the first one: the suite shares a database, and once it holds more than a
    // page of tenants the one under test can sit on a later page.
    private async Task<(List<string> Slugs, int Total)> ListedAsync(HttpClient client)
    {
        var slugs = new List<string>();
        for (var page = 1; ; page++)
        {
            var response = await client.GetAsync($"/api/tenants?pageSize=100&page={page}", Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            var items = body.GetProperty("items");
            slugs.AddRange(items.EnumerateArray().Select(i => i.GetProperty("slug").GetString()!));
            var total = body.GetProperty("totalItems").GetInt32();
            if (items.GetArrayLength() == 0 || slugs.Count >= total) return (slugs, total);
        }
    }
}
