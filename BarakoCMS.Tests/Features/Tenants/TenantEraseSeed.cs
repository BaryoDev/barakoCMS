using System.Text.Json;
using barakoCMS.Features.Screens;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Filters;
using barakoCMS.Infrastructure.Links;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Rollups;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.Diagnostics;
using BarakoCMS.ExternalAuth;
using BarakoCMS.FeatureFlags;
using JasperFx.Events.Daemon;
using Marten;
using Npgsql;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>The rows <see cref="TenantExportSeed"/> leaves out, so an erase has one of each kind of row to remove.</summary>
internal static class TenantEraseSeed
{
    /// <summary>Tables no document maps, which an erase has to find by the start of their names.</summary>
    public const string VectorTable = CoreTenantDocuments.AiVectorTablePrefix + "999999";
    public const string KeptDeliveriesTable = CoreTenantDocuments.KeptDeliveriesTablePrefix + "999999";

    public static async Task PartitionAsync(IDocumentStore store, string slug, CancellationToken ct)
    {
        await using var session = store.LightweightSession(slug);
        session.Store(new barakoCMS.Features.Config.TestCases.ConfigTestCase { Id = Guid.NewGuid(), Key = "erase-case" });
        session.Store(new barakoCMS.Features.Tenants.Exports.TenantExportJob
        {
            Id = Guid.NewGuid(), State = barakoCMS.Features.Tenants.Exports.TenantExportState.Completed, FinishedAt = DateTimeOffset.UtcNow,
        });
        session.Store(new barakoCMS.Features.Tenants.Imports.TenantImportJob
        {
            Id = Guid.NewGuid(), State = barakoCMS.Features.Tenants.Imports.TenantImportState.Completed, FinishedAt = DateTimeOffset.UtcNow,
        });
        session.Store(new SiteShareLink { Id = Guid.NewGuid(), KeyHash = $"{slug}-share", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
        session.Store(new SignedLinkUse { Id = $"{slug}-link" });
        session.Store(new ScreenDefinition { Id = Guid.NewGuid(), Slug = $"erase-{Guid.NewGuid():N}" });
        session.Store(new UserGroup { Id = Guid.NewGuid() });
        session.Store(new LocaleSettings());
        session.Store(new BarakoCMS.Pages.PagesSettings());
        session.Store(new BlockSchema());
        session.Store(new BlockPreset { Id = Guid.NewGuid(), Props = JsonSerializer.SerializeToElement(new { }) });
        session.Store(new BlockBinding { Id = Guid.NewGuid() });
        session.Store(new QueryDefinition { Id = Guid.NewGuid(), Slug = $"erase-{Guid.NewGuid():N}" });
        session.Store(new FieldChange { Id = Guid.NewGuid() });
        session.Store(new RollupMark { Id = Guid.NewGuid() });
        session.Store(new ExternalNumberUse { Id = Guid.NewGuid() });
        session.Store(new ModuleSeededType { Id = Guid.NewGuid() });
        session.Store(new CollectionSync { Id = Guid.NewGuid(), Slug = $"erase-{Guid.NewGuid():N}", Enabled = false });
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Rows a background service reads. Each is finished, due a year from now, out of attempts or in a queue no
    /// worker asks for, so none is run or removed before the tables are read.
    /// </summary>
    public static async Task BackgroundWorkAsync(IDocumentStore store, string slug, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var later = now.AddYears(1);
        await using var session = store.LightweightSession(slug);
        session.Store(new ActionLinkUse { Key = $"{slug}-action", ConsumedAt = now, ExpiresAt = later });
        session.Store(new ContentTypeSourcingPolicy { Name = $"erase-{Guid.NewGuid():N}" });
        session.Store(new JobRecord
        {
            TrackingID = Guid.NewGuid(), TenantId = slug, QueueID = "erase-test", CommandType = "erase-test", CommandJson = "{}",
            CreatedAt = now.UtcDateTime, ExecuteAfter = later.UtcDateTime, DequeueAfter = later.UtcDateTime,
            ExpireOn = later.AddYears(1).UtcDateTime,
        });
        session.Store(new barakoCMS.Features.Workflows.MissedWorkflowTrigger
        {
            Id = $"{slug}-missed", EventType = "erase", ContentId = Guid.NewGuid(), TenantId = slug, RecordedAt = now.UtcDateTime,
            Attempts = barakoCMS.Features.Workflows.MissedTriggerSweep.MaxAttempts,
        });
        session.Store(new PendingBuild { Id = $"{slug}-build", TenantId = slug, ActionKey = "erase", FireAt = later });
        session.Store(new PendingCdnPurge { Id = Guid.NewGuid(), Tags = ["erase"], WrittenAt = later });
        session.Store(new RollupSweepState { Day = DateOnly.FromDateTime(now.UtcDateTime), Done = true });
        session.Store(new barakoCMS.Features.Workflows.ScheduleClaim
        {
            Id = $"{slug}-claim", WorkflowId = Guid.NewGuid(), DueAt = now.UtcDateTime, ClaimedAt = now.UtcDateTime,
        });
        session.Store(new WorkflowFieldApplyMarker { Key = $"{slug}-marker", AppliedAt = now });
        StoreModuleWork(session, now);
        await session.SaveChangesAsync(ct);
    }

    private static void StoreModuleWork(IDocumentSession session, DateTimeOffset now)
    {
        session.Store(new BarakoCMS.AI.ContentEmbedding { Id = Guid.NewGuid(), ContentType = "erase", Title = "erase", Vector = [1f] });
        session.Store(new BarakoCMS.AI.ReindexJob { Id = Guid.NewGuid(), State = BarakoCMS.AI.ReindexJobState.Completed, FinishedAt = now });
        session.Store(new BarakoCMS.Import.ImportJob
        {
            Id = Guid.NewGuid(), ContentType = "erase", State = BarakoCMS.Import.ImportJobState.Completed, FinishedAt = now,
        });
        session.Store(new BarakoCMS.Import.StoredSheet
        {
            Id = Guid.NewGuid(), FileName = "erase.xlsx", Content = [1], SizeBytes = 1, CreatedAt = now, ExpiresAt = now.AddYears(1),
        });
    }

    /// <summary>The rows outside the tenant's partition that name it. Returns the id of the feature flag.</summary>
    public static async Task<Guid> SharedAsync(IDocumentStore store, string slug, string mark, CancellationToken ct)
    {
        var expires = DateTime.UtcNow.AddMinutes(10);
        var flag = new FeatureFlag { Key = $"erase-{Guid.NewGuid():N}", Enabled = true, TenantSlugs = [slug] };

        await using var shared = store.LightweightSession();
        // A domain on the registry row itself, so the tombstone has one to lose.
        var tenant = await shared.Query<Tenant>().SingleAsync(t => t.Slug == slug, ct);
        tenant.Domains = [$"{slug}.export.test"];
        shared.Store(tenant);
        shared.Store(flag);
        shared.Store(new IdempotencyRecord { Key = $"{IdempotencyKeyScope.TenantPrefix(slug)}anon" });
        shared.Store(new ServicePrincipal { TenantSlug = slug, Name = "erase-principal" });
        shared.Store(new MagicLinkToken { Email = $"link@{mark}.test", TenantSlug = slug, TokenHash = $"{slug}-magic", ExpiresAt = expires });
        shared.Store(new PasskeyCredential { CredentialId = $"{slug}-passkey", PublicKey = "k", UserId = Guid.NewGuid(), TenantSlug = slug, Name = "erase" });
        shared.Store(new PasskeyChallenge { Id = $"{slug}-challenge", Purpose = PasskeyChallenge.SignInPurpose, TenantSlug = slug, OptionsJson = "{}", ExpiresAt = expires });
        shared.Store(new PendingRegistration
        {
            Username = $"erase-{Guid.NewGuid():N}", Email = $"{Guid.NewGuid():N}@{mark}.test",
            TokenHash = $"{slug}-pending", TenantSlug = slug, ExpiresAt = expires,
        });
        shared.Store(new DeadLetterEvent
        {
            Id = Guid.NewGuid(), ProjectionName = "erase", ShardName = "all", Timestamp = DateTimeOffset.UtcNow,
            ExceptionMessage = "seeded", ExceptionType = "Seeded", EventSequence = 1, TenantId = TenantScopes.TenantIdFor(slug),
        });
        shared.Store(new OtpCode { Email = $"code@{mark}.test", CodeHash = "h", TenantSlug = slug, ExpiresAt = expires });
        shared.Store(new ExternalRoleMap { Id = slug, Claim = "groups" });
        shared.Store(new ExternalProviderSettings { Id = slug, Providers = ["oauth:google"] });
        shared.Store(new ClientError { Fingerprint = $"{slug}-error", Message = "seeded", Tenant = slug });
        shared.QueueSqlCommand(
            $"insert into {store.Options.DatabaseSchemaName}.mt_event_projection_floors (name, tenant_id, floor) values (?, ?, 1)",
            "erase", slug);
        await shared.SaveChangesAsync(ct);
        return flag.Id;
    }

    /// <summary>
    /// A scratch run for the tenant that has not been cleaned. It is running with a lease a year long, and the
    /// janitor takes only a row that is being cleaned or has lost its lease.
    /// </summary>
    public static async Task ScratchRunAsync(IDocumentStore store, string slug, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        session.Store(new ScratchRun
        {
            Id = Guid.NewGuid(), Slug = ScratchTenants.NewSlug(), RealTenant = slug, State = ScratchRunState.Running,
            StartedAt = DateTimeOffset.UtcNow, LeaseUntil = DateTimeOffset.UtcNow.AddYears(1),
        });
        await session.SaveChangesAsync(ct);
    }

    public static async Task TableSetsAsync(string connectionString, string schema, string slug, CancellationToken ct)
    {
        foreach (var table in new[] { VectorTable, KeptDeliveriesTable })
        {
            await ExecuteAsync(connectionString,
                $"create table if not exists {schema}.{table} (tenant_id varchar not null, id uuid not null); "
                + $"insert into {schema}.{table} values ('{slug}', gen_random_uuid())", ct);
        }
    }

    public static Task DropTableSetsAsync(string connectionString, string schema) =>
        ExecuteAsync(connectionString, $"drop table if exists {schema}.{VectorTable}, {schema}.{KeptDeliveriesTable}", CancellationToken.None);

    private static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
