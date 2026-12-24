using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Features.Screens;
using barakoCMS.Features.Tenants.Erase;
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
using BarakoCMS.Files;
using BarakoCMS.Files.Storage;
using FluentAssertions;
using JasperFx.Events.Daemon;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// After an erase (#897), every ordinary table in the database is read as text for the tenant's id and slug. The
/// list of tables comes from the database catalog and not from the list the erase itself works from.
/// </summary>
[Collection("Integration1")]
public class TenantEraseEveryTableTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _seeded = [];
    private readonly List<Guid> _flags = [];
    private readonly string _mark = $"mk{Guid.NewGuid():N}"[..12];

    public TenantEraseEveryTableTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    private string Schema => Store.Options.DatabaseSchemaName;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var slug in _seeded)
        {
            await EraseWhatIsLeftAsync(slug);
            await using var shared = Store.LightweightSession();
            shared.DeleteWhere<Tenant>(x => x.Slug == slug);
            shared.DeleteWhere<AuditEvent>(x => x.TenantSlug == slug || x.TargetId == slug);
            shared.DeleteWhere<OtpCode>(x => x.TenantSlug == slug);
            await shared.SaveChangesAsync();
        }

        var domain = $"@{_mark}.test";
        await using var cleanup = Store.LightweightSession();
        cleanup.DeleteWhere<User>(x => x.Email.EndsWith(domain));
        foreach (var flag in _flags)
        {
            cleanup.Delete<FeatureFlag>(flag);
        }

        await cleanup.SaveChangesAsync();
    }

    private async Task EraseWhatIsLeftAsync(string slug)
    {
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(_fixture.Services);
        for (var call = 0; call < 20; call++)
        {
            var outcome = await eraser.EraseAsync(slug, Guid.NewGuid(), "erase-test", new TenantEraseLimits(50, 100_000), CancellationToken.None);
            if (outcome.Kind != TenantEraseKind.Partial)
            {
                return;
            }
        }
    }

    [Fact]
    public async Task After_an_erase_only_the_tombstone_the_erase_audit_and_a_pending_code_name_the_tenant()
    {
        var slug = await SeedAsync();
        var other = await SeedAsync();
        var id = (await TenantProfileSeed.StoredAsync(_fixture, slug, Ct)).Id;
        var otherId = (await TenantProfileSeed.StoredAsync(_fixture, other, Ct)).Id;
        var before = await RowsNamingAsync(slug, id);
        var otherBefore = await RowsNamingAsync(other, otherId);
        before.Keys.Should().Contain(SeededTables(), "the search has to see each kind of row for its absence to mean something");
        otherBefore.Keys.Should().Contain(SeededTables());

        await EraseThroughTheApiAsync(slug);

        var after = await RowsNamingAsync(slug, id);
        var allowed = new Dictionary<string, int>
        {
            // The tombstone. It keeps every request to the slug refused, and the slug from looking free.
            [TableOf<Tenant>()] = 1,
            // The one audit row of the erase, kept in the platform's audit, which is where an operator looks.
            [TableOf<AuditEvent>()] = 1,
            // A one-time code names the tenant it was issued in, only to refuse it elsewhere. It expires within
            // ten minutes and TokenCleanupService removes it (see NotTenantOwned<OtpCode>).
            [TableOf<OtpCode>()] = 1,
        };
        after.Keys.Except(allowed.Keys).Should().BeEmpty("no other table may hold a row naming the erased tenant");
        after.ToDictionary(t => t.Key, t => t.Value.Count).Should().BeEquivalentTo(allowed);
        after[TableOf<AuditEvent>()].Single().Should().Contain(TenantEraser.AuditAction);
        (await RowsNamingAsync(other, otherId)).Should().BeEquivalentTo(otherBefore, "another tenant's rows keep their content");
    }

    private async Task EraseThroughTheApiAsync(string slug)
    {
        var client = await _fixture.CreateClientAsync("SuperAdmin");
        var complete = false;
        for (var call = 0; call < 10 && !complete; call++)
        {
            var response = await client.PostAsJsonAsync($"/api/tenants/{slug}/erase", new { confirm = slug }, Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            complete = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("complete").GetBoolean();
        }

        complete.Should().BeTrue("the erase has to finish before the tables are read");
    }

    /// <summary>Every row of every ordinary table that holds the slug or the id as text, by table, in a stable order.</summary>
    private async Task<Dictionary<string, List<string>>> RowsNamingAsync(string slug, Guid id)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        var tables = await TablesAsync(connection);
        tables.Should().Contain((Schema, "mt_events"), "a catalog query that lists nothing would pass every check");

        var hits = new Dictionary<string, List<string>>();
        foreach (var (schema, table) in tables)
        {
            await using var command = new NpgsqlCommand(
                $"""
                 select whole_row::text from "{schema}"."{table}" as whole_row
                 where strpos(lower(whole_row::text), @slug) > 0
                    or strpos(lower(whole_row::text), @id) > 0
                    or strpos(lower(whole_row::text), @bare) > 0
                 order by 1
                 """, connection);
            command.Parameters.AddWithValue("slug", slug);
            command.Parameters.AddWithValue("id", id.ToString("D"));
            command.Parameters.AddWithValue("bare", id.ToString("N"));
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                var name = $"{schema}.{table}";
                if (!hits.TryGetValue(name, out var rows))
                {
                    hits[name] = rows = [];
                }

                rows.Add(reader.GetString(0));
            }
        }

        return hits;
    }

    private static async Task<List<(string Schema, string Table)>> TablesAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            """
            select n.nspname, c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where c.relkind = 'r' and n.nspname <> 'information_schema' and n.nspname not like 'pg\_%'
            """, connection);
        var tables = new List<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            tables.Add((reader.GetString(0), reader.GetString(1)));
        }

        return tables;
    }

    private string TableOf<T>() =>
        Store.Options.AllKnownDocumentTypes().Single(m => m.DocumentType == typeof(T)).TableName.QualifiedName;

    private string[] SeededTables() =>
    [
        TableOf<Content>(), TableOf<ContentTypeDefinition>(), TableOf<UrlRedirect>(), TableOf<StoredFile>(), TableOf<FileBlob>(),
        TableOf<barakoCMS.Features.Config.Packages.TenantPackage>(), TableOf<barakoCMS.Features.Config.Packages.TenantPackageFile>(),
        TableOf<WorkflowDefinition>(), TableOf<WorkflowRun>(), TableOf<WorkflowExecutionLog>(), TableOf<RequestDefinition>(),
        TableOf<Connector>(), TableOf<ConnectorSecret>(), TableOf<StorageSettings>(), TableOf<OutboxMessage>(),
        TableOf<WebhookDelivery>(), TableOf<Tenant>(), TableOf<Role>(), TableOf<Membership>(), TableOf<ApiKey>(),
        TableOf<AuditEvent>(), TableOf<TenantDomain>(), TableOf<TenantSettings>(), TableOf<Station>(), TableOf<EmailSettings>(),
        TableOf<CdnPurgeSettings>(), TableOf<barakoCMS.Features.Config.TestCases.ConfigTestCase>(),
        TableOf<barakoCMS.Features.Tenants.Exports.TenantExportJob>(), TableOf<barakoCMS.Features.Tenants.Imports.TenantImportJob>(),
        TableOf<SiteShareLink>(), TableOf<SignedLinkUse>(), TableOf<ScreenDefinition>(), TableOf<UserGroup>(),
        TableOf<LocaleSettings>(), TableOf<BlockSchema>(), TableOf<BlockPreset>(), TableOf<BlockBinding>(),
        TableOf<QueryDefinition>(), TableOf<FieldChange>(), TableOf<RollupMark>(), TableOf<ExternalNumberUse>(),
        TableOf<ModuleSeededType>(), TableOf<CollectionSync>(), TableOf<IdempotencyRecord>(), TableOf<ServicePrincipal>(),
        TableOf<MagicLinkToken>(), TableOf<PasskeyCredential>(), TableOf<PasskeyChallenge>(), TableOf<PendingRegistration>(),
        TableOf<DeadLetterEvent>(), TableOf<OtpCode>(), TableOf<ExternalRoleMap>(), TableOf<ExternalProviderSettings>(),
        TableOf<ClientError>(), TableOf<FeatureFlag>(),
        $"{Schema}.mt_events", $"{Schema}.mt_streams", $"{Schema}.mt_event_projection_floors", $"{Schema}.barako_number_counters",
    ];

    /// <summary>A switched off tenant with a row in every place this test knows of. The export seed fills most of them.</summary>
    private async Task<string> SeedAsync()
    {
        // Long and random, so a row that holds it by chance is not possible.
        var slug = $"zq{Guid.NewGuid():N}";
        _seeded.Add(slug);
        await TenantExportSeed.SeedAsync(Store, slug, 2, _mark, TenantStatus.Suspended, secrets: true, Ct);
        await SeedPartitionAsync(slug);
        await SeedSharedAsync(slug);
        return slug;
    }

    private async Task SeedPartitionAsync(string slug)
    {
        await using var session = Store.LightweightSession(slug);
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
        session.Store(new BlockSchema());
        session.Store(new BlockPreset { Id = Guid.NewGuid(), Props = JsonSerializer.SerializeToElement(new { }) });
        session.Store(new BlockBinding { Id = Guid.NewGuid() });
        session.Store(new QueryDefinition { Id = Guid.NewGuid(), Slug = $"erase-{Guid.NewGuid():N}" });
        session.Store(new FieldChange { Id = Guid.NewGuid() });
        session.Store(new RollupMark { Id = Guid.NewGuid() });
        session.Store(new ExternalNumberUse { Id = Guid.NewGuid() });
        session.Store(new ModuleSeededType { Id = Guid.NewGuid() });
        session.Store(new CollectionSync { Id = Guid.NewGuid(), Slug = $"erase-{Guid.NewGuid():N}", Enabled = false });
        await session.SaveChangesAsync(Ct);
    }

    private async Task SeedSharedAsync(string slug)
    {
        var expires = DateTime.UtcNow.AddMinutes(10);
        var flag = new FeatureFlag { Key = $"erase-{Guid.NewGuid():N}", Enabled = true, TenantSlugs = [slug] };
        _flags.Add(flag.Id);

        await using var shared = Store.LightweightSession();
        shared.Store(flag);
        shared.Store(new IdempotencyRecord { Key = $"{IdempotencyKeyScope.TenantPrefix(slug)}anon" });
        shared.Store(new ServicePrincipal { TenantSlug = slug, Name = "erase-principal" });
        shared.Store(new MagicLinkToken { Email = $"link@{_mark}.test", TenantSlug = slug, TokenHash = $"{slug}-magic", ExpiresAt = expires });
        shared.Store(new PasskeyCredential { CredentialId = $"{slug}-passkey", PublicKey = "k", UserId = Guid.NewGuid(), TenantSlug = slug, Name = "erase" });
        shared.Store(new PasskeyChallenge { Id = $"{slug}-challenge", Purpose = PasskeyChallenge.SignInPurpose, TenantSlug = slug, OptionsJson = "{}", ExpiresAt = expires });
        shared.Store(new PendingRegistration
        {
            Username = $"erase-{Guid.NewGuid():N}", Email = $"{Guid.NewGuid():N}@{_mark}.test",
            TokenHash = $"{slug}-pending", TenantSlug = slug, ExpiresAt = expires,
        });
        shared.Store(new DeadLetterEvent
        {
            Id = Guid.NewGuid(), ProjectionName = "erase", ShardName = "all", Timestamp = DateTimeOffset.UtcNow,
            ExceptionMessage = "seeded", ExceptionType = "Seeded", EventSequence = 1, TenantId = TenantScopes.TenantIdFor(slug),
        });
        shared.Store(new OtpCode { Email = $"code@{_mark}.test", CodeHash = "h", TenantSlug = slug, ExpiresAt = expires });
        shared.Store(new ExternalRoleMap { Id = slug, Claim = "groups" });
        shared.Store(new ExternalProviderSettings { Id = slug, Providers = ["oauth:google"] });
        shared.Store(new ClientError { Fingerprint = $"{slug}-error", Message = "seeded", Tenant = slug });
        shared.QueueSqlCommand($"insert into {Schema}.mt_event_projection_floors (name, tenant_id, floor) values (?, ?, 1)", "erase", slug);
        await shared.SaveChangesAsync(Ct);
    }
}
