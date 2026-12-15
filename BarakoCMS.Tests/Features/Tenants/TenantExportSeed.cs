using barakoCMS.Events;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using BarakoCMS.Files;
using Marten;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A tenant with a row in every kind of place and a sentinel in every place a secret can sit, shared by the export
/// and import tests so the two read the same data.
/// </summary>
internal static class TenantExportSeed
{
    /// <summary>The text of the package file the seeded tenant installed, which the archive holds as stored.</summary>
    public const string PackageFileJson = "{\"package\":{\"name\":\"export-package\",\"version\":\"1.0.0\"}}";

    /// <summary>A tenant with rows in each kind of place and a secret in every place one can sit, marked with <paramref name="mark"/>.</summary>
    public static async Task<string> SeedAsync(
        IDocumentStore store, string slug, int scale, string mark, TenantStatus status, bool secrets, CancellationToken ct)
    {
        await using (var perTenant = store.LightweightSession(slug))
        {
            for (var i = 0; i < scale; i++)
            {
                var stream = Guid.NewGuid();
                // The type has a token field, and the entries hold a token under it, the key in either case.
                perTenant.Store(TypeWithToken($"export_{i}"));
                perTenant.Store(new Content
                {
                    Id = Guid.NewGuid(), ContentType = $"export_{i}",
                    Data = new() { ["v"] = mark, ["note"] = $"line one\nline two {i}", [i % 2 == 0 ? "claim" : "Claim"] = secrets ? "SENT_CONTENT_TOKEN" : "plain-token" },
                });
                perTenant.Store(new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{slug}/{i}", ToPath = $"/{mark}" });
                perTenant.Events.StartStream<Content>(stream, new ContentCreated(
                    stream, $"export_{i}", new Dictionary<string, object> { ["v"] = mark },
                    ContentStatus.Draft, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow));

                var key = $"private/{Guid.NewGuid():N}.pdf";
                perTenant.Store(new StoredFile { Id = Guid.NewGuid(), FileName = $"export-{i}.pdf", StorageKey = key, Size = 3, ContentType = "application/pdf" });
                perTenant.Store(new FileBlob { Id = key, Data = [7, (byte)i, 9] });
            }

            perTenant.Store(new barakoCMS.Features.Config.Packages.TenantPackage { Name = "export-package", Version = "1.0.0", Hash = new string('a', 64) });
            perTenant.Store(new barakoCMS.Features.Config.Packages.TenantPackageFile { Json = PackageFileJson, Sha256 = new string('a', 64) });
            if (secrets)
            {
                SeedSecrets(perTenant, slug);
            }

            await perTenant.SaveChangesAsync(ct);
        }

        await using var shared = store.LightweightSession();
        shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = $"{mark}-name", Status = status });
        for (var i = 0; i < scale; i++)
        {
            var user = Guid.NewGuid();
            shared.Store(new User { Id = user, Username = $"ex-{user:n}"[..14], Email = $"{user:n}@{mark}.test", PasswordHash = "SENT_PASSWORD_HASH", RoleIds = [] });
            shared.Store(new Role { Id = Guid.NewGuid(), Name = $"export-role-{slug}-{i}", TenantSlug = slug });
            shared.Store(new Membership { Id = Guid.NewGuid(), UserId = user, TenantSlug = slug });
            shared.Store(new ApiKey { Name = $"export-{i}", KeyHash = $"SENT_APIKEY_HASH-{slug}-{i}", TenantSlug = slug });
            shared.Store(new AuditEvent { Action = "export.seeded", TenantSlug = slug, Metadata = new() { ["mark"] = mark } });
            var domain = TenantDomain.Claim($"{slug}-{i}.export.test", slug);
            domain.Token = "SENT_DOMAIN_TOKEN";
            shared.Store(domain);
            shared.QueueSqlCommand(
                $"insert into {store.Options.DatabaseSchemaName}.barako_number_counters (tenant_id, series, period, last_value) values (?, ?, ?, 1)",
                slug, $"export-{i}", "all");
        }

        shared.Store(new TenantSettings
        {
            Id = TenantSettings.IdForTenant(slug), TenantSlug = slug,
            ProtectedValues = new() { ["Mail.Key"] = "SENT_SETTING_PROTECTED" },
            Values = new() { [TenantSettings.ValueKey("Email.Smtp", "From")] = $"from@{mark}.test" },
        });
        shared.Store(new Station { Id = Guid.NewGuid(), Name = "export-station", TenantSlug = slug, KeyHash = $"SENT_STATION_HASH-{slug}" });
        shared.Store(new EmailSettings { Id = EmailSettings.IdForTenant(slug), TenantSlug = slug, ProtectedApiKey = "SENT_EMAIL_KEY", FromAddress = $"from@{mark}.test" });
        shared.Store(new CdnPurgeSettings { Id = CdnPurgeSettings.IdForTenant(slug), TenantSlug = slug, ProtectedToken = "SENT_CDN_TOKEN" });
        await shared.SaveChangesAsync(ct);
        return slug;
    }

    public static ContentTypeDefinition TypeWithToken(string name) => new()
    {
        Id = Guid.NewGuid(), Name = name,
        Fields =
        [
            new FieldDefinition { Name = "v", Type = "text" },
            new FieldDefinition { Name = "claim", Type = "token", Sensitivity = SensitivityLevel.Hidden },
        ],
    };

    private static void SeedSecrets(IDocumentSession session, string slug)
    {
        var branch = """[{"Type":"Webhook","Parameters":{"Url":"https://example.invalid/b","Secret":"protected:SENT_WF_BRANCH"}}]""";
        var timeout = """[{"Type":"Webhook","Parameters":{"Url":"https://example.invalid/t","Secret":"protected:SENT_WF_TIMEOUT"}}]""";
        var workflow = new WorkflowDefinition
        {
            Id = Guid.NewGuid(), Name = "export-flow", TriggerContentType = "export_0", TriggerEvent = "Created",
            Actions =
            [
                new WorkflowAction
                {
                    Type = "Webhook",
                    Parameters = new() { ["Url"] = "https://example.invalid/hook", ["Secret"] = "protected:SENT_WF_TOP", ["Event"] = "kept-event-name" },
                    Compensate = new WorkflowCompensation
                    {
                        Type = "Webhook",
                        Parameters = new() { ["Url"] = "https://example.invalid/undo", ["Secret"] = "protected:SENT_WF_COMP" },
                    },
                },
                new WorkflowAction
                {
                    Type = "Conditional",
                    Parameters = new() { ["Condition"] = "true", ["ThenActions"] = branch, ["OnTimeout"] = timeout },
                },
            ],
        };
        session.Store(workflow);
        session.Store(new WorkflowRun
        {
            // Finished, so the host's own workflow worker leaves it alone. A pending run is picked up and rewritten under the test.
            Status = RunStatus.Succeeded,
            Id = Guid.NewGuid(), WorkflowDefinitionId = workflow.Id, WorkflowName = workflow.Name, ContentType = "export_0", TriggerEvent = "Created",
            ParkedKey = "SENT_PARKED",
            Actions =
            [
                new WorkflowActionAttempt
                {
                    Status = AttemptStatus.Succeeded,
                    ActionType = "Webhook",
                    Parameters = new() { ["Url"] = "https://example.invalid/run", ["Secret"] = "SENT_RUN_PARAM", ["Event"] = "run-kept" },
                    Outputs = new() { ["access_token"] = "SENT_RUN_OUT", ["orderId"] = "run-order-42" },
                    Wait = new WorkflowWait
                    {
                        Kind = WorkflowWait.CallbackKind, Key = "SENT_WAIT_KEY", Nonce = "SENT_WAIT_NONCE", Deadline = DateTimeOffset.UtcNow.AddHours(1),
                        Received = new() { ["api_key"] = "SENT_RUN_RECEIVED", ["status"] = "ok" },
                    },
                },
                new WorkflowActionAttempt
                {
                    Status = AttemptStatus.Succeeded,
                    ActionType = "Conditional",
                    Parameters = new() { ["ThenActions"] = """[{"Type":"Webhook","Parameters":{"Secret":"SENT_RUN_BRANCH","Url":"u"}}]""" },
                },
            ],
        });
        session.Store(new WorkflowExecutionLog
        {
            Id = Guid.NewGuid(), WorkflowId = workflow.Id, Redacted = false,
            Actions = [new ActionExecutionLog
            {
                ActionType = "Webhook", ResolvedParameters = new() { ["Secret"] = "SENT_LOG_PARAM", ["Url"] = "u" }, ErrorMessage = "failed with SENT_LOG_ERROR",
            }],
        });
        session.Store(new RequestDefinition
        {
            Id = Guid.NewGuid(), Name = "export-request", Slug = "export-request", ConnectorSlug = "export-connector",
            HeaderTemplates = new() { ["Authorization"] = "Bearer SENT_REQUEST_HEADER", ["X-Kept"] = "kept-header-value" },
        });
        var connector = new Connector
        {
            Id = Guid.NewGuid(), Name = "export-connector", Slug = "export-connector", BaseUrl = "https://example.invalid",
            SecretKeys = ["ApiToken"], Settings = new() { ["Region"] = "eu", ["ClientSecret"] = "SENT_CONNECTOR_SETTING" },
        };
        session.Store(connector);
        session.Store(new ConnectorSecret { Id = Guid.NewGuid(), ConnectorId = connector.Id, Key = "ApiToken", ProtectedValue = "SENT_CONNECTOR_SECRET" });
        session.Store(new BarakoCMS.Files.Storage.StorageSettings
        {
            S3 = new BarakoCMS.Files.Storage.ObjectStorageSettings { Bucket = "kept-bucket", AccessKey = "SENT_S3_ACCESS", ProtectedSecretKey = "SENT_S3_SECRET" },
        });
        session.Store(new OutboxMessage { Id = Guid.NewGuid(), Tenant = slug, Url = "https://example.invalid/o", Secret = "SENT_OUTBOX_SECRET", Body = "{}" });
        session.Store(new WebhookDelivery
        {
            Id = Guid.NewGuid(), WorkflowId = workflow.Id, Url = "https://example.invalid/d",
            RequestHeaders = new() { ["Authorization"] = "SENT_DELIVERY_HEADER" },
        });
    }

}
