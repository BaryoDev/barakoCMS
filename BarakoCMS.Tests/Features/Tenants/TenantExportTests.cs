using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using barakoCMS.Events;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using BarakoCMS.Files;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The full tenant export: two tenants with a row in every kind of place, one exported, and the archive read back.
/// Every proof of the spec is here: the archive covers the list the erase removes, nothing of the other tenant is
/// in it, no secret is in it in any form, the hashes hold, a killed job resumes with no duplicate line, and the
/// routes answer what they say to who they say it to.
/// </summary>
/// <remarks>
/// The runs are driven by calling the runner, with the queue switched off for the job (<see cref="TenantExportService.EnqueueRuns"/>),
/// so nothing else works on a job while a test reads it. The seeding follows <c>TenantEraseTests</c>, with a sentinel
/// string in every place a secret can be.
/// </remarks>
[Collection("IntegrationSerial")]
public class TenantExportTests : IAsyncLifetime
{
    private const string Own = "own-sentinel-4417";
    private const string Foreign = "foreign-sentinel-9082";

    /// <summary>The text of the package file the seeded tenant installed, which the archive holds as stored.</summary>
    private const string PackageFileJson = "{\"package\":{\"name\":\"export-package\",\"version\":\"1.0.0\"}}";

    /// <summary>Everywhere a secret can sit, in its protected form too. None may be in any entry of the archive.</summary>
    private static readonly string[] Secrets =
    [
        "SENT_CONNECTOR_SECRET", "SENT_S3_SECRET", "SENT_S3_ACCESS", "SENT_EMAIL_KEY", "SENT_CDN_TOKEN", "SENT_APIKEY_HASH",
        "SENT_STATION_HASH", "SENT_PASSWORD_HASH", "SENT_SETTING_PROTECTED", "SENT_DOMAIN_TOKEN", "SENT_WF_TOP", "SENT_WF_BRANCH",
        "SENT_WF_TIMEOUT", "SENT_WF_COMP", "SENT_REQUEST_HEADER", "SENT_RUN_PARAM", "SENT_RUN_BRANCH", "SENT_RUN_OUT",
        "SENT_RUN_RECEIVED", "SENT_WAIT_KEY", "SENT_WAIT_NONCE", "SENT_PARKED", "SENT_LOG_PARAM", "SENT_LOG_ERROR",
        "SENT_OUTBOX_SECRET", "SENT_DELIVERY_HEADER", "SENT_CONNECTOR_SETTING", "SENT_CONTENT_TOKEN", "SENT_SHARED_TOKEN", "plain-token",
    ];

    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _seeded = [];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"barako-export-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program>? _host;
    private string? _extraTable;

    public TenantExportTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> Host => _host ??= _fixture.WithSettings(new Dictionary<string, string?>
    {
        ["Tenants:Export:Directory"] = _directory,
        ["Tenants:Export:BatchSize"] = "2",
        ["Tenants:Export:PartMaxRows"] = "3",
    });

    private IDocumentStore Store => Host.Services.GetRequiredService<IDocumentStore>();

    private TenantExportService Exports
    {
        get
        {
            var service = Host.Services.GetRequiredService<TenantExportService>();
            service.EnqueueRuns = false;
            return service;
        }
    }

    private TenantExportRunner Runner => Host.Services.GetRequiredService<TenantExportRunner>();

    private TenantDocumentWalker Walker => Host.Services.GetRequiredService<TenantDocumentWalker>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        var refused = new List<string>();
        if (_host is not null)
        {
            var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
            foreach (var slug in _seeded)
            {
                await using var shared = Store.LightweightSession();
                var tenant = await shared.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug);
                if (tenant is null || tenant.Status == TenantStatus.Erased)
                {
                    continue;
                }

                tenant.Status = TenantStatus.Suspended;
                shared.Store(tenant);
                await shared.SaveChangesAsync();

                var outcome = await eraser.EraseAsync(slug, Guid.NewGuid(), "export-test", new TenantEraseLimits(50, 100_000), CancellationToken.None);
                if (outcome.Kind == TenantEraseKind.Refused)
                {
                    // A refusal here means a test left an export active, and every later start in the shared database would be refused.
                    refused.Add($"{slug}: {outcome.Message}");
                }
            }
        }

        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }

        if (_extraTable is not null)
        {
            // Dropped after the erase above, which still counts it: the host's list holds the source until the host goes.
            await using var connection = new Npgsql.NpgsqlConnection(_fixture.ConnectionString);
            await connection.OpenAsync();
            await using var drop = new Npgsql.NpgsqlCommand($"drop table if exists {_extraTable}", connection);
            await drop.ExecuteNonQueryAsync();
        }

        refused.Should().BeEmpty("a test must end with no export queued or running");
    }

    private static string NewHandle() => $"ex-{Guid.NewGuid():N}"[..16];

    /// <summary>The same job run to the end, one slice at a time, the way the queue would.</summary>
    private async Task<TenantExportJob> RunToEndAsync(string slug, bool includeAudit = false)
    {
        var started = await Exports.StartAsync(slug, includeAudit, Guid.NewGuid(), "export-test", Ct);
        started.Kind.Should().Be(TenantExportKind.Ok, started.Message);
        for (var slice = 0; slice < 50; slice++)
        {
            if (!await Runner.RunAsync(slug, started.Job!.Id, TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        var job = (await Exports.FindAsync(slug, started.Job!.Id, Ct))!;
        job.State.Should().Be(TenantExportState.Completed, job.Message);
        return job;
    }

    /// <summary>Moves a job's expiry. The job mapping is optimistic, so the write reads the job first and names the version it read.</summary>
    private async Task SetExpiryAsync(string slug, Guid jobId, DateTimeOffset expiresAt)
    {
        await using var write = Store.LightweightSession(slug);
        var stored = (await write.LoadAsync<TenantExportJob>(jobId, Ct))!;
        stored.ExpiresAt = expiresAt;
        write.UpdateExpectedVersion(stored, (await write.MetadataForAsync(stored, Ct)).CurrentVersion);
        await write.SaveChangesAsync(Ct);
    }

    private string ArchivePath(string slug, TenantExportJob job) => new TenantExportPaths(_directory).Archive(slug, job.Id);

    private static Dictionary<string, byte[]> Unzip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entries = new Dictionary<string, byte[]>();
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            entries[entry.FullName] = buffer.ToArray();
        }

        return entries;
    }

    private static JsonElement ManifestOf(Dictionary<string, byte[]> entries) =>
        JsonDocument.Parse(entries["manifest.json"]).RootElement.Clone();

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static IEnumerable<string> Lines(byte[] bytes) =>
        Text(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    // ---------------------------------------------------------------- seeding

    /// <summary>A tenant with rows in each kind of place and a secret in every place one can sit, marked with <paramref name="mark"/>.</summary>
    private async Task<string> SeedAsync(
        int scale, string mark, TenantStatus status = TenantStatus.Suspended, string? handle = null, bool secrets = true)
    {
        var slug = handle ?? NewHandle();
        _seeded.Add(slug);

        await using (var perTenant = Store.LightweightSession(slug))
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

            await perTenant.SaveChangesAsync(Ct);
        }

        await using var shared = Store.LightweightSession();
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
                $"insert into {Store.Options.DatabaseSchemaName}.barako_number_counters (tenant_id, series, period, last_value) values (?, ?, ?, 1)",
                slug, $"export-{i}", "all");
        }

        shared.Store(new TenantSettings
        {
            Id = TenantSettings.IdForTenant(slug), TenantSlug = slug,
            ProtectedValues = new() { ["Mail.Key"] = "SENT_SETTING_PROTECTED" },
            Values = new() { ["Site.Name"] = mark },
        });
        shared.Store(new Station { Id = Guid.NewGuid(), Name = "export-station", TenantSlug = slug, KeyHash = $"SENT_STATION_HASH-{slug}" });
        shared.Store(new EmailSettings { Id = Guid.NewGuid(), TenantSlug = slug, ProtectedApiKey = "SENT_EMAIL_KEY", FromAddress = $"from@{mark}.test" });
        shared.Store(new CdnPurgeSettings { Id = Guid.NewGuid(), TenantSlug = slug, ProtectedToken = "SENT_CDN_TOKEN" });
        await shared.SaveChangesAsync(Ct);
        return slug;
    }

    private static ContentTypeDefinition TypeWithToken(string name) => new()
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

    // ---------------------------------------------------------------- proofs

    /// <summary>What a manifest and the walker disagree on, as lines. Empty means the archive accounts for every row.</summary>
    private static List<string> Discrepancies(JsonElement manifest, TenantDocumentCounts counts, long ownAudit, long ownJobs)
    {
        var accounted = new Dictionary<string, long>();
        foreach (var source in manifest.GetProperty("sources").EnumerateArray())
        {
            accounted[source.GetProperty("name").GetString()!] = source.GetProperty("rows").GetInt64();
        }

        foreach (var left in manifest.GetProperty("notExported").EnumerateArray())
        {
            accounted[left.GetProperty("source").GetString()!] = left.GetProperty("rows").GetInt64();
        }

        var lines = new List<string>();
        foreach (var count in counts.Counts)
        {
            // The export writes its own audit rows and its own job after it counted, and those are not in the archive.
            var expected = count.Rows - (count.DocumentType == typeof(AuditEvent) ? ownAudit : 0) - (count.DocumentType == typeof(TenantExportJob) ? ownJobs : 0);
            if (!accounted.TryGetValue(count.Name, out var rows))
            {
                lines.Add($"{count.Name}: in no list of the manifest, the walker counts {count.Rows}");
            }
            else if (rows != expected)
            {
                lines.Add($"{count.Name}: manifest {rows}, walker {expected}");
            }
        }

        lines.AddRange(accounted.Keys.Except(counts.Counts.Select(c => c.Name)).Select(n => $"{n}: in the manifest, not counted by the walker"));
        return lines;
    }

    private async Task<(long Audit, long Jobs)> OwnRowsAsync(string slug)
    {
        await using var query = Store.QuerySession();
        var audit = await query.Query<AuditEvent>().CountAsync(a => a.TenantSlug == slug && a.Action.StartsWith("tenant.export."), Ct);
        await using var tenant = Store.QuerySession(slug);
        return (audit, await tenant.Query<TenantExportJob>().CountAsync(Ct));
    }

    [Fact]
    public async Task The_archive_accounts_for_every_row_the_erase_counts_and_a_missing_source_is_caught()
    {
        var other = NewHandle();
        var slug = await SeedAsync(3, Own, handle: $"{other}-a");
        await SeedAsync(2, Foreign, handle: other);
        var job = await RunToEndAsync(slug);
        var manifest = ManifestOf(Unzip(ArchivePath(slug, job)));
        var counts = await Walker.CountAsync(slug, Ct);
        var (audit, jobs) = await OwnRowsAsync(slug);

        manifest.GetProperty("sources").GetArrayLength().Should().BeGreaterThan(10, "the tenant has rows in many sources");
        counts.Total.Should().BeGreaterThan(30);
        Discrepancies(manifest, counts, audit, jobs).Should().BeEmpty(
            "every source the walker counts is either written with its row count or named under notExported with it");

        // The same count taken from the bytes of the zip and not from the numbers the manifest states: for each source,
        // the lines of the entries the manifest names for it, which for the members is members.ndjson and not a data folder.
        var entries = Unzip(ArchivePath(slug, job));
        var written = manifest.GetProperty("sources").EnumerateArray().Where(s => s.GetProperty("parts").GetArrayLength() > 0).ToList();
        List<string> LineGaps(Dictionary<string, byte[]> zip) =>
        [
            .. written
                .Select(s => (Name: s.GetProperty("name").GetString()!, Paths: s.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("path").GetString()!).ToList()))
                .Select(x => (x.Name, x.Paths, Actual: x.Paths.Sum(path => zip.TryGetValue(path, out var bytes) ? (long)Lines(bytes).Count() : 0),
                    Expected: counts.Counts.Single(c => c.Name == x.Name).Rows
                        - (x.Name == typeof(AuditEvent).FullName ? audit : 0) - (x.Name == typeof(TenantExportJob).FullName ? jobs : 0)))
                .Where(x => x.Actual != x.Expected)
                .Select(x => $"{x.Name}: {x.Actual} lines in the zip, {x.Expected} rows counted"),
        ];

        LineGaps(entries).Should().BeEmpty("every row the walker counts is a line in the zip");
        var members = written.Single(s => s.GetProperty("name").GetString() == typeof(Membership).FullName);
        members.GetProperty("parts")[0].GetProperty("path").GetString().Should().Be("members.ndjson");
        Lines(entries["members.ndjson"]).Should().HaveCount(3, "the tenant holds three memberships and each is one line");

        // Nothing is written where the check above does not look: every entry but the manifest and the file bytes is named by a source.
        var named = written.SelectMany(s => s.GetProperty("parts").EnumerateArray()).Select(p => p.GetProperty("path").GetString()!).ToHashSet();
        entries.Keys.Where(k => k != "manifest.json" && !k.StartsWith("files/")).Should().BeSubsetOf(named, "an entry no source names is a row nobody counted");

        // Red: the same check on a zip that lost one part names the source.
        var lost = entries.Keys.First(k => k.StartsWith($"data/{TenantExportPaths.SourceFolder(typeof(Content).FullName!)}/"));
        LineGaps(entries.Where(e => e.Key != lost).ToDictionary(e => e.Key, e => e.Value)).Should().ContainSingle().Which.Should().StartWith(typeof(Content).FullName);

        // Red: a manifest with a source left out of both lists does not pass.
        var withoutOne = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(manifest.GetRawText())!;
        var kept = withoutOne["notExported"].EnumerateArray().Skip(1).ToList();
        withoutOne["notExported"] = JsonSerializer.SerializeToElement(kept);
        Discrepancies(JsonSerializer.SerializeToElement(withoutOne), counts, audit, jobs).Should().NotBeEmpty();

        manifest.GetProperty("notExported").EnumerateArray().Select(e => e.GetProperty("source").GetString())
            .Should().Contain("events").And.Contain(typeof(ConnectorSecret).FullName);
    }

    [Fact]
    public async Task A_tenant_with_rows_in_a_vectors_table_exports_without_them_and_the_manifest_counts_them_as_not_exported()
    {
        // The module's table is made at run time and only where pgvector is installed, so the test makes a table with the
        // module's name and a tenant id column and no vector type: the walker reads the name and the column, nothing else.
        var table = $"{CoreTenantDocuments.AiVectorTablePrefix}7";
        var schema = Store.Options.DatabaseSchemaName;
        var other = NewHandle();
        var slug = await SeedAsync(2, Own, handle: $"{other}-a");
        var foreign = await SeedAsync(2, Foreign, handle: other);
        await using var connection = new Npgsql.NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        async Task RunSqlAsync(string sql)
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await RunSqlAsync($"create table if not exists {schema}.{table} (tenant_id varchar not null, id uuid not null, embedding text not null, primary key (tenant_id, id))");
        try
        {
            foreach (var (tenant, count) in new[] { (slug, 4), (foreign, 3) })
            {
                for (var i = 0; i < count; i++)
                {
                    await RunSqlAsync($"insert into {schema}.{table} values ('{TenantScopes.TenantIdFor(tenant)}', gen_random_uuid(), 'VECTOR_SENTINEL_{tenant}')");
                }
            }

            (await Walker.CountAsync(slug, Ct)).Counts.Single(c => c.Name == CoreTenantDocuments.AiVectorTablePrefix + "*").Rows
                .Should().Be(4, "the walker counts this tenant's rows in the table and nobody else's");

            var job = await RunToEndAsync(slug);
            var entries = Unzip(ArchivePath(slug, job));
            var manifest = ManifestOf(entries);

            var left = manifest.GetProperty("notExported").EnumerateArray()
                .Single(e => e.GetProperty("source").GetString() == CoreTenantDocuments.AiVectorTablePrefix + "*");
            left.GetProperty("rows").GetInt64().Should().Be(4);
            left.GetProperty("reason").GetString().Should().Contain("Indexing again rebuilds them");
            manifest.GetProperty("sources").EnumerateArray()
                .Should().NotContain(s => s.GetProperty("name").GetString() == CoreTenantDocuments.AiVectorTablePrefix + "*");
            entries.Values.Select(Text).Should().NotContain(t => t.Contains("VECTOR_SENTINEL"), "no row of the table is in any entry");
            Discrepancies(manifest, await Walker.CountAsync(slug, Ct), 0, 0)
                .Where(d => d.StartsWith(CoreTenantDocuments.AiVectorTablePrefix)).Should().BeEmpty();
        }
        finally
        {
            await RunSqlAsync($"drop table if exists {schema}.{table}");
        }
    }

    [Fact]
    public async Task Nothing_of_another_tenant_is_in_the_archive()
    {
        var other = NewHandle();
        var slug = await SeedAsync(3, Own, handle: $"{other}-a");
        await SeedAsync(3, Foreign, handle: other);
        var job = await RunToEndAsync(slug, includeAudit: true);
        var entries = Unzip(ArchivePath(slug, job));

        entries.Keys.Should().Contain(k => k.StartsWith("data/")).And.Contain("members.ndjson");
        entries.Values.Select(Text).Where(t => t.Contains(Own)).Should().NotBeEmpty("the tenant's own sentinel is in the archive");
        foreach (var (name, bytes) in entries)
        {
            var text = Text(bytes);
            text.Should().NotContain(Foreign, name);
            text.Should().NotContain(other + "\"", $"{name}: the other tenant's slug and partition id are not in a line");
            text.Should().NotContain($"@{Foreign}.test", name);
        }
    }

    [Fact]
    public async Task No_secret_is_in_any_entry_in_clear_or_protected_form_and_what_is_kept_is_there()
    {
        var slug = await SeedAsync(2, Own);
        var job = await RunToEndAsync(slug, includeAudit: true);
        var entries = Unzip(ArchivePath(slug, job));
        var all = string.Join('\n', entries.Select(e => $"{e.Key}\n{Text(e.Value)}"));

        foreach (var secret in Secrets)
        {
            all.Should().NotContain(secret, $"{secret} is a secret seeded in the tenant");
        }

        // The same rows are in the archive, so the scan above looked at something.
        all.Should().Contain("export-flow").And.Contain("kept-event-name").And.Contain("kept-header-value")
            .And.Contain("run-order-42").And.Contain("Region");
        var manifest = ManifestOf(entries);
        var redacted = manifest.GetProperty("redactedFields").EnumerateArray().Select(r => r.GetProperty("field").GetString()).ToList();
        redacted.Should().Contain(["Actions.Parameters (credential)", "Actions.Compensate.Parameters (credential)",
            "Actions.Parameters (credential in a branch)", "Actions.Outputs (credential)", "Settings (credential)", "Data (token field)"]);
        redacted.Should().Contain("ProtectedValues").And.Contain("KeyHash").And.Contain("Token");
    }

    [Fact]
    public async Task Part_hashes_match_the_manifest_and_a_flipped_byte_does_not()
    {
        var slug = await SeedAsync(4, Own);
        var job = await RunToEndAsync(slug);
        var entries = Unzip(ArchivePath(slug, job));
        var manifest = ManifestOf(entries);

        var parts = manifest.GetProperty("sources").EnumerateArray().SelectMany(s => s.GetProperty("parts").EnumerateArray()).ToList();
        parts.Should().HaveCountGreaterThan(5);
        foreach (var part in parts)
        {
            var bytes = entries[part.GetProperty("path").GetString()!];
            Convert.ToHexStringLower(SHA256.HashData(bytes)).Should().Be(part.GetProperty("sha256").GetString());
            bytes.Length.Should().Be(part.GetProperty("bytes").GetInt32());
            Lines(bytes).Count().Should().Be(part.GetProperty("rows").GetInt32());
        }

        foreach (var entry in manifest.GetProperty("entries").EnumerateArray())
        {
            Convert.ToHexStringLower(SHA256.HashData(entries[entry.GetProperty("path").GetString()!])).Should().Be(entry.GetProperty("sha256").GetString());
        }

        var first = parts[0];
        var flipped = (byte[])entries[first.GetProperty("path").GetString()!].Clone();
        flipped[0] ^= 0xFF;
        Convert.ToHexStringLower(SHA256.HashData(flipped)).Should().NotBe(first.GetProperty("sha256").GetString());

        var path = ArchivePath(slug, job);
        job.ArchiveSha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path, Ct))));
        job.ArchiveBytes.Should().Be(new FileInfo(path).Length);
    }

    [Fact]
    public async Task The_archive_carries_the_package_file_a_tenant_installed_and_not_another_tenants()
    {
        var other = NewHandle();
        var slug = await SeedAsync(1, Own, handle: $"{other}-a");
        await SeedAsync(1, Foreign, handle: other);
        await using (var write = Store.LightweightSession(other))
        {
            write.Store(new barakoCMS.Features.Config.Packages.TenantPackageFile { Json = "{\"foreign-package-file\":true}", Sha256 = new string('b', 64) });
            await write.SaveChangesAsync(Ct);
        }

        var job = await RunToEndAsync(slug);
        var entries = Unzip(ArchivePath(slug, job));

        var lines = entries.Where(e => e.Key.StartsWith($"data/{typeof(barakoCMS.Features.Config.Packages.TenantPackageFile).FullName}/"))
            .SelectMany(e => Lines(e.Value)).ToList();
        lines.Should().HaveCount(1, "the tenant installed one package");
        JsonDocument.Parse(lines[0]).RootElement.GetProperty("Json").GetString().Should().Be(PackageFileJson);
        string.Join('\n', entries.Where(e => e.Key != "manifest.json").Select(e => Text(e.Value))).Should().NotContain("foreign-package-file");
    }

    [Fact]
    public async Task One_document_is_one_line_and_a_parts_rows_are_whole_documents()
    {
        var slug = await SeedAsync(3, Own);
        var job = await RunToEndAsync(slug);
        var entries = Unzip(ArchivePath(slug, job));

        var contentLines = entries.Where(e => e.Key.StartsWith($"data/{typeof(Content).FullName}/")).SelectMany(e => Lines(e.Value)).ToList();
        contentLines.Should().HaveCount(3);
        foreach (var line in contentLines)
        {
            using var parsed = JsonDocument.Parse(line);
            parsed.RootElement.ValueKind.Should().Be(JsonValueKind.Object);
        }

        string.Join('\n', contentLines).Should().Contain("line one\\nline two", "a line break inside a value is escaped, so the document stays on one line");
        entries.Where(e => e.Key.StartsWith($"data/{typeof(Content).FullName}/")).Should().HaveCountGreaterThan(0)
            .And.OnlyContain(e => e.Value.Length > 0);
    }

    [Fact]
    public async Task A_killed_job_resumes_from_its_cursor_and_the_archive_has_no_duplicate_line()
    {
        var slug = await SeedAsync(8, Own, secrets: false);
        var started = await Exports.StartAsync(slug, false, Guid.NewGuid(), "export-test", Ct);
        var jobId = started.Job!.Id;
        var work = new TenantExportPaths(_directory).WorkDirectory(slug, jobId);

        // The crash comes after the second part is renamed to its final name and before the job saves its cursor, so the file
        // is on disk and the job does not know it.
        Runner.AfterPartFile = parts => parts == 2 ? throw new IOException("killed") : Task.CompletedTask;
        try
        {
            await FluentActions.Awaiting(() => Runner.RunAsync(slug, jobId, TimeSpan.FromMinutes(5), Ct)).Should().ThrowAsync<IOException>();
        }
        finally
        {
            Runner.AfterPartFile = null;
        }

        var midway = (await Exports.FindAsync(slug, jobId, Ct))!;
        midway.State.Should().Be(TenantExportState.Running);
        midway.Sources.Sum(s => s.Parts.Count).Should().Be(1, "one part was committed with its cursor before the crash");
        Directory.EnumerateFiles(work, "part-*.ndjson", SearchOption.AllDirectories).Should().HaveCount(2, "the second part is on disk and the job never saved it");

        while (await Runner.RunAsync(slug, jobId, TimeSpan.FromMinutes(5), Ct))
        {
        }

        var job = (await Exports.FindAsync(slug, jobId, Ct))!;
        job.State.Should().Be(TenantExportState.Completed, job.Message);
        var entries = Unzip(ArchivePath(slug, job));
        var manifest = ManifestOf(entries);
        var counts = await Walker.CountAsync(slug, Ct);
        var (audit, jobs) = await OwnRowsAsync(slug);
        Discrepancies(manifest, counts, audit, jobs).Should().BeEmpty("a line written twice or lost shows as a row count that differs from the walker's");

        var dataEntries = entries.Keys.Where(k => k.StartsWith("data/")).ToList();
        dataEntries.Should().HaveCountGreaterThan(5);
        manifest.GetProperty("sources").EnumerateArray().SelectMany(s => s.GetProperty("parts").EnumerateArray())
            .Select(p => p.GetProperty("path").GetString()).Should().BeEquivalentTo(dataEntries.Append("members.ndjson"), "the archive holds the parts the manifest names and nothing else");
        foreach (var part in dataEntries)
        {
            Lines(entries[part]).Should().OnlyHaveUniqueItems(part);
        }

        var contentParts = entries.Where(e => e.Key.StartsWith($"data/{typeof(Content).FullName}/")).ToList();
        contentParts.Should().HaveCountGreaterThan(1, "eight rows at three a part are more than one part");
        contentParts.SelectMany(p => Lines(p.Value)).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("Id").GetGuid())
            .Should().HaveCount(8).And.OnlyHaveUniqueItems();
    }

    private TenantExportCommandHandler HandlerFor(params (string Key, string Value)[] settings) =>
        new(Runner, Exports, new ConfigurationBuilder()
                .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))
                .Build(),
            NullLogger<TenantExportCommandHandler>.Instance);

    /// <summary>Takes the runs a test queued with a delay out of the queue, so no worker of the host meets them later.</summary>
    private async Task DropQueuedRunsAsync(string slug, Guid jobId)
    {
        await using var session = Store.LightweightSession(slug);
        session.DeleteWhere<barakoCMS.Models.JobRecord>(
            r => r.CommandType.Contains("TenantExportCommand") && r.CommandJson.Contains(jobId.ToString()));
        await session.SaveChangesAsync(Ct);
    }

    private async Task<int> QueuedRunsAsync(string slug, Guid jobId)
    {
        await using var session = Store.QuerySession(slug);
        return await session.Query<barakoCMS.Models.JobRecord>()
            .CountAsync(r => r.CommandType.Contains("TenantExportCommand") && r.CommandJson.Contains(jobId.ToString()), Ct);
    }

    /// <summary>Cancels the job if there is one, so a test that fails half way leaves nothing queued or running behind it.</summary>
    private async Task CancelAsync(string slug, Guid jobId)
    {
        if (await Exports.FindAsync(slug, jobId, Ct) is { } job)
        {
            await Exports.ExpireAsync(slug, job, "test", Ct);
        }
    }

    private async Task<Guid> StartJobAsync(string slug) =>
        (await Exports.StartAsync(slug, false, Guid.NewGuid(), "export-test", Ct)).Job!.Id;

    [Fact]
    public async Task A_job_whose_runs_each_close_a_part_and_then_fail_is_failed_when_the_queue_gives_up()
    {
        const int attempts = 3;
        var slug = await SeedAsync(8, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        var handler = HandlerFor(("Jobs:MaxAttempts", attempts.ToString()));
        var command = new TenantExportCommand { TenantId = slug, JobId = jobId };

        // Every run closes one part and then fails, the way the queue sees a run that gets somewhere and then breaks:
        // one record, retried in place, with its attempt count going up.
        Runner.AfterPart = _ => throw new IOException("disk");
        try
        {
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                await FluentActions.Awaiting(() => handler.ExecuteAsync(command, Ct)).Should().ThrowAsync<IOException>();

                var job = (await Exports.FindAsync(slug, jobId, Ct))!;
                job.Sources.Sum(p => p.Parts.Count).Should().Be(attempt, "each run closed one part before it failed");
                if (attempt < attempts)
                {
                    job.FailedRuns.Should().Be(attempt, "a closed part does not clear the count the queue is also keeping");
                    job.State.Should().Be(TenantExportState.Running);
                    job.Message.Should().Be(TenantExportMessages.Retrying);
                }
            }

            var failed = (await Exports.FindAsync(slug, jobId, Ct))!;
            failed.State.Should().Be(TenantExportState.Failed, "the queue gives up on the last failure");
            failed.Message.Should().Be(TenantExportMessages.Failed);
            failed.FinishedAt.Should().NotBeNull();
        }
        finally
        {
            Runner.AfterPart = null;
            await CancelAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task The_count_of_failed_runs_is_cleared_when_a_run_queues_its_successor_and_not_when_a_part_closes()
    {
        var slug = await SeedAsync(8, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        try
        {
            (await Runner.NoteFailureAsync(slug, jobId, 5, Ct)).Should().BeFalse();
            (await Exports.FindAsync(slug, jobId, Ct))!.FailedRuns.Should().Be(1);

            Runner.AfterPart = parts => parts == 1 ? throw new IOException("disk") : Task.CompletedTask;
            try
            {
                await FluentActions.Awaiting(() => Runner.RunAsync(slug, jobId, TimeSpan.FromMinutes(5), Ct)).Should().ThrowAsync<IOException>();
            }
            finally
            {
                Runner.AfterPart = null;
            }

            var closed = (await Exports.FindAsync(slug, jobId, Ct))!;
            closed.Sources.Sum(p => p.Parts.Count).Should().Be(1);
            closed.FailedRuns.Should().Be(1, "the record the queue is counting for is the same one after a closed part");

            // An hour out, so no worker of this host picks the queued run up.
            await Exports.QueueAsync(slug, jobId, TimeSpan.FromHours(1), Ct);

            var queued = (await Exports.FindAsync(slug, jobId, Ct))!;
            queued.FailedRuns.Should().Be(0, "the successor is a new queue record with a count of its own");
            queued.Sources.Sum(p => p.Parts.Count).Should().Be(1);
            queued.State.Should().Be(TenantExportState.Running);
            (await QueuedRunsAsync(slug, jobId)).Should().Be(1);
        }
        finally
        {
            await DropQueuedRunsAsync(slug, jobId);
            await CancelAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task A_cancel_that_lands_while_a_successor_is_queued_is_not_written_over_and_nothing_is_queued()
    {
        var slug = await SeedAsync(2, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        try
        {
            (await Runner.NoteFailureAsync(slug, jobId, 5, Ct)).Should().BeFalse();
            var held = (await Exports.FindAsync(slug, jobId, Ct))!;

            // After the read and before the save, so only the version the session remembers can refuse the write.
            Exports.BeforeQueueWrite = async () => await Exports.ExpireAsync(slug, held, "cancelled", Ct);
            await Exports.QueueAsync(slug, jobId, TimeSpan.FromHours(1), Ct);

            (await QueuedRunsAsync(slug, jobId)).Should().Be(0, "the refused write held the queued run too, and the cancelled job is not queued again");
            var job = (await Exports.FindAsync(slug, jobId, Ct))!;
            job.State.Should().Be(TenantExportState.Expired, "the cancel is not written over");
            job.Message.Should().Be("cancelled");
            job.FailedRuns.Should().Be(1, "the clearing was part of the refused write");
        }
        finally
        {
            Exports.BeforeQueueWrite = null;
            await DropQueuedRunsAsync(slug, jobId);
            await CancelAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task A_job_cancelled_before_it_is_read_is_not_queued_and_keeps_its_count()
    {
        var slug = await SeedAsync(2, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        try
        {
            (await Runner.NoteFailureAsync(slug, jobId, 5, Ct)).Should().BeFalse();
            await Exports.ExpireAsync(slug, (await Exports.FindAsync(slug, jobId, Ct))!, "cancelled", Ct);

            await Exports.QueueAsync(slug, jobId, TimeSpan.FromHours(1), Ct);

            (await QueuedRunsAsync(slug, jobId)).Should().Be(0, "a job that is cancelled when it is read is not queued again");
            var job = (await Exports.FindAsync(slug, jobId, Ct))!;
            job.State.Should().Be(TenantExportState.Expired);
            job.Message.Should().Be("cancelled");
            job.FailedRuns.Should().Be(1, "the cancelled job is not written");
        }
        finally
        {
            await DropQueuedRunsAsync(slug, jobId);
            await CancelAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task A_cancel_that_lands_before_the_save_reads_the_stored_job_ends_the_run_and_stands()
    {
        var slug = await SeedAsync(2, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        var held = (await Exports.FindAsync(slug, jobId, Ct))!;

        try
        {
            Runner.BeforeSaveRead = async () =>
            {
                Runner.BeforeSaveRead = null;
                await Exports.ExpireAsync(slug, held, "cancelled", Ct);
            };

            (await Runner.RunAsync(slug, jobId, TimeSpan.FromMinutes(5), Ct)).Should().BeFalse("the run ends when it sees the cancel");

            var job = (await Exports.FindAsync(slug, jobId, Ct))!;
            job.State.Should().Be(TenantExportState.Expired, "the run's copy of the job is not written over the cancel");
            job.Message.Should().Be("cancelled");
        }
        finally
        {
            Runner.BeforeSaveRead = null;
            await CancelAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task A_save_refused_for_a_reason_other_than_a_cancel_is_read_again_and_queues_one_successor()
    {
        var slug = await SeedAsync(2, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        try
        {
            (await Runner.NoteFailureAsync(slug, jobId, 5, Ct)).Should().BeFalse();
            var before = (await Exports.FindAsync(slug, jobId, Ct))!;

            // Somebody else writes the job once after it was read, which changes its version but cancels nothing.
            var writes = 0;
            Exports.BeforeQueueWrite = async () =>
            {
                if (writes++ == 0)
                {
                    await SetExpiryAsync(slug, jobId, DateTimeOffset.UtcNow.AddHours(5));
                }
            };

            await Exports.QueueAsync(slug, jobId, TimeSpan.FromHours(1), Ct);

            writes.Should().Be(2, "the first save was refused and the second went through");
            (await QueuedRunsAsync(slug, jobId)).Should().Be(1, "the refused save queued nothing, the second queued one");
            var job = (await Exports.FindAsync(slug, jobId, Ct))!;
            job.FailedRuns.Should().Be(0);
            job.State.Should().Be(before.State, "queueing a successor clears the count and changes nothing else, the state included");
        }
        finally
        {
            Exports.BeforeQueueWrite = null;
            await DropQueuedRunsAsync(slug, jobId);
            await CancelAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task A_save_refused_three_times_throws_so_the_queue_counts_the_attempt_and_queues_nothing()
    {
        var slug = await SeedAsync(2, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        try
        {
            (await Runner.NoteFailureAsync(slug, jobId, 5, Ct)).Should().BeFalse();
            var writes = 0;
            Exports.BeforeQueueWrite = async () => await SetExpiryAsync(slug, jobId, DateTimeOffset.UtcNow.AddHours(5 + writes++));

            await FluentActions.Awaiting(() => Exports.QueueAsync(slug, jobId, TimeSpan.FromHours(1), Ct))
                .Should().ThrowAsync<Exception>().Where(e => barakoCMS.ConcurrencyConflict.Is(e));

            writes.Should().Be(3, "the save is tried three times and then the refusal goes out");
            (await QueuedRunsAsync(slug, jobId)).Should().Be(0);
            (await Exports.FindAsync(slug, jobId, Ct))!.FailedRuns.Should().Be(1, "nothing was cleared");
        }
        finally
        {
            Exports.BeforeQueueWrite = null;
            await DropQueuedRunsAsync(slug, jobId);
            await CancelAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task A_job_id_with_no_row_queues_nothing_and_does_not_throw()
    {
        var slug = await SeedAsync(1, Own, secrets: false);
        var missing = Guid.NewGuid();
        try
        {
            await Exports.QueueAsync(slug, missing, TimeSpan.FromHours(1), Ct);

            (await QueuedRunsAsync(slug, missing)).Should().Be(0);
        }
        finally
        {
            await DropQueuedRunsAsync(slug, missing);
        }
    }

    [Fact]
    public async Task A_job_of_another_tenant_is_not_queued_here()
    {
        var owner = await SeedAsync(1, Own, secrets: false);
        var other = await SeedAsync(1, Foreign, secrets: false);
        var jobId = await StartJobAsync(owner);
        try
        {
            // The version is read by id alone, so it is found. The job is read through the tenant's session, so it is not.
            await Exports.QueueAsync(other, jobId, TimeSpan.FromHours(1), Ct);

            (await QueuedRunsAsync(other, jobId)).Should().Be(0);
            (await QueuedRunsAsync(owner, jobId)).Should().Be(0);
        }
        finally
        {
            await DropQueuedRunsAsync(other, jobId);
            await CancelAsync(owner, jobId);
        }
    }

    [Fact]
    public async Task A_job_that_is_already_cancelled_is_not_queued_again_even_with_no_count_to_clear()
    {
        var slug = await SeedAsync(2, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        try
        {
            await CancelAsync(slug, jobId);
            (await Exports.FindAsync(slug, jobId, Ct))!.FailedRuns.Should().Be(0);

            await Exports.QueueAsync(slug, jobId, TimeSpan.FromHours(1), Ct);

            (await QueuedRunsAsync(slug, jobId)).Should().Be(0);
            (await Exports.FindAsync(slug, jobId, Ct))!.State.Should().Be(TenantExportState.Expired);
        }
        finally
        {
            await DropQueuedRunsAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task A_run_cancelled_at_the_lease_is_noted_on_the_job_and_the_cancellation_goes_on_to_the_queue()
    {
        var slug = await SeedAsync(8, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        try
        {
            Runner.AfterPart = _ =>
            {
                lease.Cancel();
                throw new OperationCanceledException(lease.Token);
            };

            await FluentActions.Awaiting(() => HandlerFor().ExecuteAsync(new TenantExportCommand { TenantId = slug, JobId = jobId }, lease.Token))
                .Should().ThrowAsync<OperationCanceledException>("the queue counts a cancelled run as a failed attempt");

            var job = (await Exports.FindAsync(slug, jobId, Ct))!;
            job.FailedRuns.Should().Be(1, "the job counts the attempt the queue counted");
            job.Message.Should().Be(TenantExportMessages.Retrying);
            job.State.Should().Be(TenantExportState.Running);
        }
        finally
        {
            Runner.AfterPart = null;
            await CancelAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task A_run_that_fails_with_another_exception_after_the_lease_ran_out_is_still_noted()
    {
        var slug = await SeedAsync(8, Own, secrets: false);
        var jobId = await StartJobAsync(slug);
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        try
        {
            Runner.AfterPart = _ =>
            {
                lease.Cancel();
                throw new IOException("disk");
            };

            await FluentActions.Awaiting(() => HandlerFor().ExecuteAsync(new TenantExportCommand { TenantId = slug, JobId = jobId }, lease.Token))
                .Should().ThrowAsync<IOException>("the queue gets the run's own exception");

            lease.IsCancellationRequested.Should().BeTrue();
            var job = (await Exports.FindAsync(slug, jobId, Ct))!;
            job.FailedRuns.Should().Be(1, "the queue counts every failure, whatever the exception, so the job does too");
            job.Message.Should().Be(TenantExportMessages.Retrying);
        }
        finally
        {
            Runner.AfterPart = null;
            await CancelAsync(slug, jobId);
        }
    }

    [Fact]
    public async Task An_active_tenant_exports_with_consistent_false_and_a_suspended_one_with_true()
    {
        var active = await SeedAsync(1, Own, TenantStatus.Active, secrets: false);
        var suspended = await SeedAsync(1, Own, TenantStatus.Suspended, secrets: false);

        ManifestOf(Unzip(ArchivePath(active, await RunToEndAsync(active)))).GetProperty("consistent").GetBoolean().Should().BeFalse();
        ManifestOf(Unzip(ArchivePath(suspended, await RunToEndAsync(suspended)))).GetProperty("consistent").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task The_audit_log_is_written_only_when_asked_for_and_the_exports_own_audit_rows_are_always_there()
    {
        var plain = await SeedAsync(1, Own, secrets: false);
        var asked = await SeedAsync(1, Own, secrets: false);
        var audit = typeof(AuditEvent).FullName!;

        var withoutJob = await RunToEndAsync(plain);
        var without = Unzip(ArchivePath(plain, withoutJob));
        without.Keys.Should().NotContain(k => k.StartsWith($"data/{audit}/"));
        ManifestOf(without).GetProperty("notExported").EnumerateArray().Should().Contain(e => e.GetProperty("source").GetString() == audit);

        var withJob = await RunToEndAsync(asked, includeAudit: true);
        var with = Unzip(ArchivePath(asked, withJob));
        with.Keys.Should().Contain(k => k.StartsWith($"data/{audit}/"));
        string.Join('\n', with.Where(e => e.Key.StartsWith($"data/{audit}/")).SelectMany(e => Lines(e.Value))).Should().Contain("tenant.export.requested");

        await using var query = Store.QuerySession();
        var rows = await query.Query<AuditEvent>().Where(a => a.TenantSlug == plain && a.Action.StartsWith("tenant.export.")).ToListAsync(Ct);
        rows.Select(r => r.Action).Should().Contain([TenantExportRunner.RequestedAction, TenantExportRunner.CompletedAction]);
        var completed = rows.Single(r => r.Action == TenantExportRunner.CompletedAction);
        completed.Metadata!["archiveSha256"].ToString().Should().Be(withoutJob.ArchiveSha256);
        completed.Metadata.Should().ContainKey("jobId").And.ContainKey("sources").And.ContainKey("bytes");
        completed.ActorUsername.Should().Be("export-test");
        JsonSerializer.Serialize(rows).Should().NotContain("SENT_");
    }

    [Fact]
    public async Task The_files_contributor_writes_the_bytes_and_names_a_file_whose_bytes_are_gone()
    {
        var slug = await SeedAsync(3, Own, secrets: false);
        Guid orphan;
        await using (var session = Store.LightweightSession(slug))
        {
            orphan = Guid.NewGuid();
            session.Store(new StoredFile { Id = orphan, FileName = "gone.pdf", StorageKey = "private/gone.pdf", Size = 3, ContentType = "application/pdf" });
            await session.SaveChangesAsync(Ct);
        }

        var job = await RunToEndAsync(slug);
        var entries = Unzip(ArchivePath(slug, job));
        var manifest = ManifestOf(entries);

        entries.Keys.Count(k => k.StartsWith("files/")).Should().Be(3);
        entries.Where(e => e.Key.StartsWith("files/")).Select(e => e.Value.Length).Should().OnlyContain(n => n == 3);
        manifest.GetProperty("files").GetProperty("count").GetInt32().Should().Be(3);
        manifest.GetProperty("files").GetProperty("bytes").GetInt64().Should().Be(9);
        manifest.GetProperty("files").GetProperty("missing").EnumerateArray().Select(m => m.GetString()).Should().Equal($"files/{orphan}");
        job.MissingCount.Should().Be(1);
    }

    [Fact]
    public async Task An_entry_of_an_account_shared_type_loses_its_token_and_an_entry_of_no_known_type_stops_the_export()
    {
        var slug = await SeedAsync(0, Own, secrets: false);
        var shared = $"shared_{Guid.NewGuid():n}"[..20];
        await using (var session = Store.LightweightSession())
        {
            // The tenant belongs to the default account, so a type that account owns is shared to it and the tenant holds no definition.
            session.Store(new AccountContentType { Id = Guid.NewGuid(), AccountId = TenantAccount.DefaultId, Name = shared, Definition = TypeWithToken(shared) });
            await session.SaveChangesAsync(Ct);
        }

        await using (var session = Store.LightweightSession(slug))
        {
            session.Store(new Content { Id = Guid.NewGuid(), ContentType = shared, Data = new() { ["v"] = "kept-value", ["Claim"] = "SENT_SHARED_TOKEN" } });
            await session.SaveChangesAsync(Ct);
        }

        var job = await RunToEndAsync(slug);
        var entries = Unzip(ArchivePath(slug, job));
        var text = string.Join('\n', entries.Values.Select(Text));

        text.Should().Contain("kept-value").And.NotContain("SENT_SHARED_TOKEN");
        ManifestOf(entries).GetProperty("redactedFields").EnumerateArray()
            .Should().Contain(r => r.GetProperty("field").GetString() == "Data (token field)" && r.GetProperty("rows").GetInt64() == 1);

        // An entry of a type nobody defined: its token fields cannot be told from data, so nothing is written.
        await using (var session = Store.LightweightSession(slug))
        {
            session.Store(new Content { Id = Guid.NewGuid(), ContentType = "no_such_type", Data = new() { ["claim"] = "SENT_SHARED_TOKEN" } });
            await session.SaveChangesAsync(Ct);
        }

        var started = await Exports.StartAsync(slug, false, Guid.NewGuid(), "export-test", Ct);
        started.Kind.Should().Be(TenantExportKind.Ok, started.Message);
        while (await Runner.RunAsync(slug, started.Job!.Id, TimeSpan.FromMinutes(5), Ct))
        {
        }

        var failed = (await Exports.FindAsync(slug, started.Job!.Id, Ct))!;
        failed.State.Should().Be(TenantExportState.Failed);
        failed.Message.Should().Be(TenantExportMessages.UnknownContentType);
        Directory.EnumerateFiles(_directory, "*.zip", SearchOption.AllDirectories).Where(f => f.Contains(failed.Id.ToString("N"))).Should().BeEmpty();
    }

    // ---------------------------------------------------------------- routes

    private async Task<HttpClient> PlatformAsync()
    {
        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("SuperAdmin"));
        return client;
    }

    private async Task<HttpClient> MemberOnlySuperAdminAsync(string slug)
    {
        var userId = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            session.Store(new User { Id = userId, Username = $"ex-{userId:n}"[..14], Email = $"ex-{userId:n}@example.com", RoleIds = [] });
            session.Store(new Membership
            {
                Id = Guid.NewGuid(), UserId = userId, TenantSlug = slug, Status = MembershipStatus.Active, RoleIds = [SystemRoles.SuperAdminRoleId],
            });
            await session.SaveChangesAsync(Ct);
        }

        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _fixture.CreateToken(["SuperAdmin"], userId.ToString(), new Dictionary<string, string> { ["tenant"] = slug }));
        client.DefaultRequestHeaders.Add("X-Tenant", slug);
        return client;
    }

    [Fact]
    public async Task The_routes_refuse_who_they_should_and_answer_what_they_say()
    {
        Exports.EnqueueRuns = false;
        var slug = await SeedAsync(1, Own, secrets: false);
        var home = await SeedAsync(0, Own, TenantStatus.Active, secrets: false);
        var routes = $"/api/tenants/{slug}/exports";

        (await Host.CreateClient().PostAsJsonAsync(routes, new { }, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var admin = await _fixture.CreateClientAsync("Admin");
        admin.BaseAddress = Host.CreateClient().BaseAddress;
        var adminClient = Host.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("Admin"));
        (await adminClient.PostAsJsonAsync(routes, new { }, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a tenant's own admin does not hold manage_tenants");
        var member = await MemberOnlySuperAdminAsync(home);
        var refused = await member.PostAsJsonAsync(routes, new { }, Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a SuperAdmin membership inside a tenant is not a platform role");
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain(PlatformScope.DeploymentWideMessage);

        var platform = await PlatformAsync();
        (await platform.PostAsJsonAsync("/api/tenants/default/exports", new { }, Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await platform.PostAsJsonAsync($"/api/tenants/{NewHandle()}/exports", new { }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var start = await platform.PostAsJsonAsync(routes, new { includeAudit = false }, Ct);
        start.StatusCode.Should().Be(HttpStatusCode.Accepted, await start.Content.ReadAsStringAsync(Ct));
        var created = await start.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = created.GetProperty("id").GetGuid();
        created.GetProperty("state").GetString().Should().Be("Queued");

        // With room for ten, so the refusal can only be about this handle.
        var config = Host.Services.GetRequiredService<IConfiguration>();
        config["Tenants:Export:MaxRunning"] = "10";
        try
        {
            var again = await platform.PostAsJsonAsync(routes, new { }, Ct);
            again.StatusCode.Should().Be(HttpStatusCode.Conflict, "one export of the handle at a time");
            (await again.Content.ReadAsStringAsync(Ct)).Should().Contain("already queued or running");
        }
        finally
        {
            config["Tenants:Export:MaxRunning"] = null;
        }

        (await platform.GetAsync($"{routes}/{id}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await platform.GetAsync($"{routes}/{id}/download", Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict, "nothing to download until it has finished");
        (await adminClient.GetAsync($"{routes}/{id}", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await member.GetAsync($"{routes}/{id}/download", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "authorised again on the download");

        // Another tenant cannot read this job by guessing its id.
        var neighbour = await SeedAsync(0, Foreign, secrets: false);
        (await platform.GetAsync($"/api/tenants/{neighbour}/exports/{id}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await platform.DeleteAsync($"/api/tenants/{neighbour}/exports/{id}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Finish it, download it, let it expire.
        while (await Runner.RunAsync(slug, id, TimeSpan.FromMinutes(5), Ct))
        {
        }

        var download = await platform.GetAsync($"{routes}/{id}/download", Ct);
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        download.Content.Headers.ContentDisposition!.FileName.Should().Be($"{slug}.tenant-export.zip");
        download.Headers.Contains("Accept-Ranges").Should().BeTrue();
        var body = await download.Content.ReadAsByteArrayAsync(Ct);
        body.Should().NotBeEmpty();
        var job = (await Exports.FindAsync(slug, id, Ct))!;
        Convert.ToHexStringLower(SHA256.HashData(body)).Should().Be(job.ArchiveSha256);

        await using (var query = Store.QuerySession())
        {
            (await query.Query<AuditEvent>().AnyAsync(a => a.TenantSlug == slug && a.Action == TenantExportRunner.DownloadedAction, Ct)).Should().BeTrue();
        }

        await SetExpiryAsync(slug, job.Id, DateTimeOffset.UtcNow.AddMinutes(-1));

        (await platform.GetAsync($"{routes}/{id}/download", Ct)).StatusCode.Should().Be(HttpStatusCode.Gone);
        File.Exists(ArchivePath(slug, job)).Should().BeFalse("an expired archive is removed");
        var after = await (await platform.GetAsync($"{routes}/{id}", Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        after.GetProperty("state").GetString().Should().Be("Expired");
    }

    [Fact]
    public async Task The_sweep_expires_a_finished_archive_and_removes_its_file()
    {
        var slug = await SeedAsync(1, Own, secrets: false);
        var job = await RunToEndAsync(slug);
        File.Exists(ArchivePath(slug, job)).Should().BeTrue();

        await SetExpiryAsync(slug, job.Id, DateTimeOffset.UtcNow.AddMinutes(-5));

        var sweep = ActivatorUtilities.CreateInstance<TenantExportSweepService>(Host.Services);
        (await sweep.SweepAsync(Ct)).Should().BeGreaterThan(0);

        File.Exists(ArchivePath(slug, job)).Should().BeFalse();
        (await Exports.FindAsync(slug, job.Id, Ct))!.State.Should().Be(TenantExportState.Expired);
    }

    [Fact]
    public async Task The_sweep_leaves_a_work_folder_that_is_still_being_written_or_whose_job_is_active_and_removes_a_dead_one()
    {
        var slug = await SeedAsync(1, Own, secrets: false);
        var paths = new TenantExportPaths(_directory);
        var old = DateTime.UtcNow.AddDays(-3);

        // A folder whose own time is old but that holds a part written a minute ago.
        var live = paths.WorkDirectory(slug, Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(live, "data", "src"));
        await File.WriteAllTextAsync(Path.Combine(live, "data", "src", "part-0001.ndjson"), "{}\n", Ct);

        // A folder nothing has written to for days, with no job.
        var dead = paths.WorkDirectory(slug, Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(dead, "data", "src"));
        await File.WriteAllTextAsync(Path.Combine(dead, "data", "src", "part-0001.ndjson"), "{}\n", Ct);

        // A folder of a queued job that has been quiet for days.
        var queued = await Exports.StartAsync(slug, false, Guid.NewGuid(), null, Ct);
        var held = paths.WorkDirectory(slug, queued.Job!.Id);
        Directory.CreateDirectory(Path.Combine(held, "data", "src"));
        await File.WriteAllTextAsync(Path.Combine(held, "data", "src", "part-0001.ndjson"), "{}\n", Ct);

        foreach (var folder in new[] { live, dead, held })
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Append(folder))
            {
                if (!(folder == live && path.EndsWith(".ndjson", StringComparison.Ordinal)))
                {
                    if (Directory.Exists(path))
                    {
                        Directory.SetLastWriteTimeUtc(path, old);
                    }
                    else
                    {
                        File.SetLastWriteTimeUtc(path, old);
                    }
                }
            }
        }

        await ActivatorUtilities.CreateInstance<TenantExportSweepService>(Host.Services).SweepAsync(Ct);

        Directory.Exists(live).Should().BeTrue("a part inside it was written a minute ago, though the folder's own time is old");
        Directory.Exists(held).Should().BeTrue("its job is queued");
        Directory.Exists(dead).Should().BeFalse();
        await Exports.ExpireAsync(slug, queued.Job, "test", Ct);
    }

    [Fact]
    public async Task Delete_removes_the_file_and_cancels_a_running_export()
    {
        var slug = await SeedAsync(2, Own, secrets: false);
        var platform = await PlatformAsync();
        var started = await Exports.StartAsync(slug, false, Guid.NewGuid(), "export-test", Ct);
        var jobId = started.Job!.Id;
        Runner.AfterPart = async parts =>
        {
            if (parts == 1)
            {
                (await platform.DeleteAsync($"/api/tenants/{slug}/exports/{jobId}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
            }
        };

        try
        {
            (await Runner.RunAsync(slug, jobId, TimeSpan.FromMinutes(5), Ct)).Should().BeFalse("the run ends when the cancel is seen");
        }
        finally
        {
            Runner.AfterPart = null;
        }

        var job = (await Exports.FindAsync(slug, jobId, Ct))!;
        job.State.Should().Be(TenantExportState.Expired, "the cancel is not written over");
        Directory.Exists(new TenantExportPaths(_directory).WorkDirectory(slug, jobId)).Should().BeFalse(
            "the part written after the cancel made its folder again, and the runner that sees the cancel removes it");
        FilesUnderDirectory().Should().NotContain(e => e.Contains(jobId.ToString("N")), "no work folder, temporary archive or archive of the cancelled job is left");
    }

    [Fact]
    public async Task A_cancel_that_lands_between_the_runners_read_and_its_write_is_not_written_over()
    {
        var slug = await SeedAsync(1, Own, secrets: false);
        var started = await Exports.StartAsync(slug, false, Guid.NewGuid(), "export-test", Ct);
        var jobId = started.Job!.Id;
        Runner.BeforeSaveWrite = async () =>
        {
            Runner.BeforeSaveWrite = null;
            var current = (await Exports.FindAsync(slug, jobId, Ct))!;
            await Exports.ExpireAsync(slug, current, "Removed by an operator.", Ct);
        };

        try
        {
            (await Runner.RunAsync(slug, jobId, TimeSpan.FromMinutes(5), Ct)).Should().BeFalse();
        }
        finally
        {
            Runner.BeforeSaveWrite = null;
        }

        var job = (await Exports.FindAsync(slug, jobId, Ct))!;
        job.State.Should().Be(TenantExportState.Expired, "the cancel was committed first and the runner's write was refused");
        job.Message.Should().Be("Removed by an operator.");
    }

    [Fact]
    public async Task A_start_is_refused_with_409_and_names_the_source_when_a_registered_source_has_no_export_policy()
    {
        var slug = await SeedAsync(1, Own, secrets: false);
        var table = "barako_export_unlisted_test";
        _extraTable = $"{Store.Options.DatabaseSchemaName}.{table}";
        await using (var connection = new Npgsql.NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var create = new Npgsql.NpgsqlCommand($"create table if not exists {_extraTable} (tenant_id varchar not null, id uuid not null)", connection);
            await create.ExecuteNonQueryAsync(Ct);
        }

        var platform = await PlatformAsync();
        var routes = $"/api/tenants/{slug}/exports";
        var control = await Exports.StartAsync(slug, false, Guid.NewGuid(), null, Ct);
        control.Kind.Should().Be(TenantExportKind.Ok, "with every source declared the start is accepted, so the refusal below is the missing policy");
        await Exports.ExpireAsync(slug, control.Job!, "test", Ct);
        var before = await OwnRowsAsync(slug);
        var filesBefore = FilesUnderDirectory();

        // A table that holds tenant rows, listed in the host's own list with no export policy, as a module that forgot one would be.
        Host.Services.GetRequiredService<TenantDocumentCatalog>().IncludeTenantColumnTable(table, "tenant_id");
        Host.Services.GetRequiredService<TenantDocumentWalker>().Inventory().SourcesWithoutExportPolicy.Should().Equal(table);

        var refused = await platform.PostAsJsonAsync(routes, new { }, Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain($"no export policy for {table}");
        var direct = await Exports.StartAsync(slug, false, Guid.NewGuid(), null, Ct);
        direct.Kind.Should().Be(TenantExportKind.Refused);
        direct.Names.Should().Equal($"no export policy for {table}");

        var after = await OwnRowsAsync(slug);
        after.Jobs.Should().Be(before.Jobs, "no job row is made for a refused export");
        after.Audit.Should().Be(before.Audit, "nothing is audited for a refused export");
        FilesUnderDirectory().Should().Equal(filesBefore, "no file or folder is made");
    }

    /// <summary>Every file and folder under the export directory, or none while it does not exist yet.</summary>
    private List<string> FilesUnderDirectory() =>
        Directory.Exists(_directory) ? [.. Directory.EnumerateFileSystemEntries(_directory, "*", SearchOption.AllDirectories).Order()] : [];

    [Fact]
    public async Task A_finished_export_past_its_expiry_answers_410_and_its_archive_still_on_disk_is_not_served_and_is_removed()
    {
        var slug = await SeedAsync(1, Own, secrets: false);
        var job = await RunToEndAsync(slug);
        var platform = await PlatformAsync();
        var route = $"/api/tenants/{slug}/exports/{job.Id}";
        var archive = ArchivePath(slug, job);
        File.Exists(archive).Should().BeTrue();

        (await platform.GetAsync($"{route}/download", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "before its expiry the archive is served");

        await SetExpiryAsync(slug, job.Id, DateTimeOffset.UtcNow.AddMinutes(-1));
        File.Exists(archive).Should().BeTrue("the file is still on disk, so a 410 can only come from the expiry and not from a missing file");

        var late = await platform.GetAsync($"{route}/download", Ct);
        late.StatusCode.Should().Be(HttpStatusCode.Gone);
        late.Content.Headers.ContentType?.MediaType.Should().NotBe("application/zip");
        File.Exists(archive).Should().BeFalse("an expired archive is removed");
        (await Exports.FindAsync(slug, job.Id, Ct))!.State.Should().Be(TenantExportState.Expired);
    }

    [Fact]
    public async Task A_second_export_is_refused_while_the_deployment_is_at_its_limit_and_the_cap_refuses_before_any_file()
    {
        var first = await SeedAsync(1, Own, secrets: false);
        var second = await SeedAsync(1, Own, secrets: false);
        var queued = await Exports.StartAsync(first, false, Guid.NewGuid(), null, Ct);
        queued.Kind.Should().Be(TenantExportKind.Ok);

        var busy = await Exports.StartAsync(second, false, Guid.NewGuid(), null, Ct);
        busy.Kind.Should().Be(TenantExportKind.Refused);
        busy.Message.Should().Contain("MaxRunning");

        // The job is still Queued, and a queued job refuses every later start and the erase of its tenant.
        await Exports.ExpireAsync(first, queued.Job!, "test", Ct);
    }

    [Fact]
    public async Task The_byte_cap_refuses_a_start_at_request_time_and_names_the_setting_and_no_job_or_file_is_made()
    {
        var slug = await SeedAsync(1, Own, secrets: false);
        var config = Host.Services.GetRequiredService<IConfiguration>();
        config["Tenants:Export:MaxBytes"] = "10";
        try
        {
            var over = await Exports.StartAsync(slug, false, Guid.NewGuid(), null, Ct);

            over.Kind.Should().Be(TenantExportKind.Refused);
            over.Message.Should().Contain("MaxBytes");
            over.Job.Should().BeNull();
            FilesUnderDirectory().Should().BeEmpty("no file or folder is made for a refused export");
            (await OwnRowsAsync(slug)).Jobs.Should().Be(0, "no job row is made for a refused export");
        }
        finally
        {
            config["Tenants:Export:MaxBytes"] = null;
        }

        var allowed = await Exports.StartAsync(slug, false, Guid.NewGuid(), null, Ct);
        allowed.Kind.Should().Be(TenantExportKind.Ok, "the same tenant starts when the cap is not in the way, so the refusal above was the cap");
        await Exports.ExpireAsync(slug, allowed.Job!, "test", Ct);
    }

    [Fact]
    public async Task A_tenant_with_old_job_rows_counts_its_active_job_once_toward_the_limit()
    {
        var busy = await SeedAsync(1, Own, secrets: false);
        var other = await SeedAsync(1, Own, secrets: false);
        var queued = await Exports.StartAsync(busy, false, Guid.NewGuid(), null, Ct);
        queued.Kind.Should().Be(TenantExportKind.Ok);
        await using (var session = Store.LightweightSession(busy))
        {
            for (var i = 0; i < 2; i++)
            {
                session.Store(new TenantExportJob { Id = Guid.NewGuid(), State = TenantExportState.Expired, FinishedAt = DateTimeOffset.UtcNow });
            }

            await session.SaveChangesAsync(Ct);
        }

        var config = Host.Services.GetRequiredService<IConfiguration>();
        config["Tenants:Export:MaxRunning"] = "2";
        try
        {
            // One active job is one export running, however many finished rows the tenant holds. Counted per row it was three.
            var second = await Exports.StartAsync(other, false, Guid.NewGuid(), null, Ct);
            second.Kind.Should().Be(TenantExportKind.Ok, second.Message);
            await Exports.ExpireAsync(other, second.Job!, "test", Ct);
        }
        finally
        {
            config["Tenants:Export:MaxRunning"] = null;
            await Exports.ExpireAsync(busy, queued.Job!, "test", Ct);
        }
    }

    [Fact]
    public async Task A_run_that_passes_the_cap_fails_with_a_fixed_message_and_keeps_no_file()
    {
        var slug = await SeedAsync(3, Own, secrets: false);
        var started = await Exports.StartAsync(slug, false, Guid.NewGuid(), null, Ct);
        var config = Host.Services.GetRequiredService<IConfiguration>();
        config["Tenants:Export:MaxBytes"] = "200";
        try
        {
            while (await Runner.RunAsync(slug, started.Job!.Id, TimeSpan.FromMinutes(5), Ct))
            {
            }
        }
        finally
        {
            config["Tenants:Export:MaxBytes"] = null;
        }

        var job = (await Exports.FindAsync(slug, started.Job!.Id, Ct))!;
        job.State.Should().Be(TenantExportState.Failed);
        job.Message.Should().Be(TenantExportMessages.OverCap);
        Directory.EnumerateFileSystemEntries(_directory, "*", SearchOption.AllDirectories)
            .Where(p => p.Contains(started.Job.Id.ToString("N"))).Should().BeEmpty("a truncated archive is never offered");
    }

    [Fact]
    public async Task The_routes_say_not_configured_while_no_directory_is_set()
    {
        var slug = await SeedAsync(0, Own, secrets: false);
        var client = await _fixture.CreateClientAsync("SuperAdmin");

        var response = await client.PostAsJsonAsync($"/api/tenants/{slug}/exports", new { }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("not configured");
    }

    [Fact]
    public async Task The_erase_waits_for_a_running_export_and_then_removes_its_jobs_and_archives()
    {
        var slug = await SeedAsync(2, Own, secrets: false);
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
        var started = await Exports.StartAsync(slug, false, Guid.NewGuid(), null, Ct);

        var refused = await eraser.EraseAsync(slug, Guid.NewGuid(), "export-test", new TenantEraseLimits(50, 100_000), Ct);
        refused.Kind.Should().Be(TenantEraseKind.Refused);
        refused.Message.Should().Contain("export");

        while (await Runner.RunAsync(slug, started.Job!.Id, TimeSpan.FromMinutes(5), Ct))
        {
        }

        var job = (await Exports.FindAsync(slug, started.Job!.Id, Ct))!;
        File.Exists(ArchivePath(slug, job)).Should().BeTrue();

        var erased = await eraser.EraseAsync(slug, Guid.NewGuid(), "export-test", new TenantEraseLimits(50, 100_000), Ct);

        erased.Kind.Should().Be(TenantEraseKind.Erased, erased.Message);
        (await Exports.FindAsync(slug, job.Id, Ct)).Should().BeNull("the job rows go with the tenant's rows");
        File.Exists(ArchivePath(slug, job)).Should().BeFalse("the archive goes with the tenant");
        Directory.Exists(new TenantExportPaths(_directory).TenantDirectory(slug)).Should().BeFalse();
    }

    [Fact]
    public async Task An_export_refuses_a_tenant_whose_erase_has_started()
    {
        var slug = await SeedAsync(1, Own, secrets: false);
        await using (var session = Store.LightweightSession())
        {
            var tenant = await session.Query<Tenant>().FirstAsync(t => t.Slug == slug, Ct);
            tenant.Erasure = new TenantErasure { StartedBy = Guid.NewGuid() };
            session.Store(tenant);
            await session.SaveChangesAsync(Ct);
        }

        var result = await Exports.StartAsync(slug, false, Guid.NewGuid(), null, Ct);

        result.Kind.Should().Be(TenantExportKind.Refused);
        result.Message.Should().Contain("erase");
    }

    // ---------------------------------------------------------------- units

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../b")]
    [InlineData("/etc/passwd")]
    [InlineData("a\\b")]
    [InlineData("a//b")]
    [InlineData("manifest.json")]
    [InlineData("data/x")]
    [InlineData("data")]
    [InlineData("DATA/x")]
    [InlineData("Manifest.json")]
    [InlineData("manifest.json/x")]
    [InlineData("Members.NDJSON")]
    [InlineData("")]
    [InlineData("a b")]
    public void A_contributor_entry_name_that_could_leave_the_folder_or_replace_the_manifest_is_refused(string name) =>
        TenantExportPaths.IsContributorEntryName(name).Should().BeFalse();

    [Fact]
    public void A_path_is_built_from_a_valid_handle_and_a_job_id_only()
    {
        var paths = new TenantExportPaths(_directory);

        paths.Archive("acme-site", Guid.NewGuid()).Should().StartWith(Path.GetFullPath(_directory));
        FluentActions.Invoking(() => paths.TenantDirectory("../other")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => paths.TenantDirectory("A")).Should().Throw<ArgumentException>();
        TenantExportPaths.IsContributorEntryName("files/0b1f-22").Should().BeTrue();
        TenantExportPaths.SourceFolder("a/../b c").Should().NotContain("/").And.NotContain("..");
    }

    [Fact]
    public void The_workflow_redactor_takes_credentials_out_of_every_branch_and_keeps_the_name_of_a_top_level_one()
    {
        var json = """
            {"Name":"w","Actions":[{"Type":"Conditional","Parameters":{"ThenActions":"[{\"Type\":\"Conditional\",\"Parameters\":{\"ElseActions\":\"[{\\\"Type\\\":\\\"Webhook\\\",\\\"Parameters\\\":{\\\"Secret\\\":\\\"DEEP\\\",\\\"Url\\\":\\\"u\\\"}}]\"}}]","ApiKey":"TOP"}}]}
            """;
        var node = System.Text.Json.Nodes.JsonNode.Parse(json, TenantExportRedactors.CaseInsensitive)!.AsObject();

        var changed = TenantExportRedactors.WorkflowDefinition(node);

        var text = node.ToJsonString();
        text.Should().NotContain("DEEP").And.NotContain("TOP");
        text.Should().Contain("\"ApiKey\":\"\"", "the name stays and the value does not");
        changed.Should().NotBeEmpty();
    }

    [Fact]
    public void Keys_that_differ_only_by_case_are_both_blanked_and_both_counted_and_a_camel_case_document_is_still_redacted()
    {
        var redacted = new Dictionary<string, long>();
        var twins = """{"Actions":[{"Type":"Webhook","Parameters":{"Secret":"TWIN_A","secret":"TWIN_B","Note":"kept","note":"kept too"}}]}""";

        var line = Text(TenantExportLines.Prepare(Encoding.UTF8.GetBytes(twins), [], redacted, TenantExportRedactors.WorkflowDefinition));

        line.Should().NotContain("TWIN_A").And.NotContain("TWIN_B");
        using var parsed = JsonDocument.Parse(line);
        var parameters = parsed.RootElement.GetProperty("Actions")[0].GetProperty("Parameters").EnumerateObject().ToList();
        parameters.Select(p => p.Name).Should().Equal("Secret", "secret", "Note", "note");
        parameters.Where(p => p.Name.Equals("secret", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value.GetString()).Should().Equal("", "");
        parameters.Where(p => p.Name.Equals("note", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value.GetString()).Should().Equal("kept", "kept too");
        redacted.Should().ContainKey("Actions.Parameters (credential)").WhoseValue.Should().Be(1, "one document, counted once");

        var camel = Text(TenantExportLines.Prepare(
            Encoding.UTF8.GetBytes("""{"actions":[{"type":"Webhook","parameters":{"secret":"CAMEL_SECRET"}}]}"""), [], new(), TenantExportRedactors.WorkflowDefinition));
        camel.Should().NotContain("CAMEL_SECRET");
    }

    [Fact]
    public void A_document_that_repeats_a_key_stops_the_export_with_a_fixed_message()
    {
        var act = () => TenantExportLines.Prepare(
            Encoding.UTF8.GetBytes("""{"Actions":[],"Actions":[{"Parameters":{"Secret":"REPEATED"}}]}"""), [], new(), TenantExportRedactors.WorkflowDefinition);

        act.Should().Throw<TenantExportStopException>().WithMessage(TenantExportMessages.UnreadableDocument);
    }
}
