using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Tenants.Imports.Start;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The three routes of a tenant import (#897): start, read and cancel. Archives are built in the test. The queue is switched
/// off for the jobs a start makes, so nothing works on a job while a test reads it, and the writer is a double whose
/// availability the test sets, since no production writer is available. Nothing here runs a job.
/// </summary>
[Collection("IntegrationSerial")]
public class TenantImportRoutesTests : IAsyncLifetime
{
    private const string StartRoute = "/api/tenants/{0}/imports";
    private const string OneRoute = "/api/tenants/{0}/imports/{1}";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _handles = [];
    private readonly List<Guid> _users = [];
    private readonly Dictionary<string, string?> _overrides = [];
    private readonly FakeWriter _writer = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"barako-import-routes-{Guid.NewGuid():N}");
    private bool _productionWriter;
    private bool _filesCannotErase;
    private WebApplicationFactory<Program>? _host;

    public TenantImportRoutesTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ImportDir => Directory.CreateDirectory(Path.Combine(_root, "import")).FullName;

    private WebApplicationFactory<Program> Host
    {
        get
        {
            if (_host is null)
            {
                _host = BuildHost();
                _host.Services.GetRequiredService<TenantImportService>().EnqueueRuns = false;
            }

            return _host;
        }
    }

    private IDocumentStore Store => Host.Services.GetRequiredService<IDocumentStore>();

    private IConfiguration Config => Host.Services.GetRequiredService<IConfiguration>();

    private TenantImportService Service => Host.Services.GetRequiredService<TenantImportService>();

    private void With(string key, string value)
    {
        _host.Should().BeNull("a setting is read when the host starts");
        _overrides[key] = value;
    }

    private WebApplicationFactory<Program> BuildHost()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Tenants:Import:Directory"] = ImportDir,
            ["Tenants:Export:BatchSize"] = "2",
        };
        foreach (var (key, value) in _overrides)
        {
            settings[key] = value;
        }

        return _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));

            // Program.cs reads some settings (the erasure mode) while it builds the services, before an in-memory
            // source added here is applied, so a host setting is the one that reaches them.
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices(services =>
            {
                if (!_productionWriter)
                {
                    services.RemoveAll<ITenantImportWriter>();
                    services.AddSingleton<ITenantImportWriter>(_writer);
                }

                if (_filesCannotErase)
                {
                    services.AddScoped<IFileStore, FilesThatCannotErase>();
                }
            });
        });
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            foreach (var slug in _handles)
            {
                await using (var partition = Store.LightweightSession(slug))
                {
                    partition.DeleteWhere<TenantImportJob>(x => x.Id != Guid.Empty);
                    partition.DeleteWhere<barakoCMS.Models.JobRecord>(r => r.CommandType.Contains("TenantImportCommand"));
                    await partition.SaveChangesAsync();
                }

                await using var shared = Store.LightweightSession();
                shared.DeleteWhere<Tenant>(x => x.Slug == slug);
                shared.DeleteWhere<Membership>(x => x.TenantSlug == slug);
                shared.DeleteWhere<AuditEvent>(x => x.TargetId == slug || x.TenantSlug == slug);
                await shared.SaveChangesAsync();
            }

            await using var users = Store.LightweightSession();
            foreach (var id in _users)
            {
                users.DeleteWhere<User>(u => u.Id == id);
            }

            await users.SaveChangesAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ---------------------------------------------------------------- archives

    private sealed record Archive(string Handle, string File, string Path);

    private static string NewHandle() => $"ro-{Guid.NewGuid():N}"[..16];

    private string Track(string handle)
    {
        _handles.Add(handle);
        return handle;
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string RedirectLine(string handle, int i) =>
        $"{{\"Id\":\"{Guid.NewGuid()}\",\"FromPath\":\"/{handle}/{i}\",\"ToPath\":\"/to\",\"Permanent\":false,\"Note\":null,\"CreatedAt\":\"2026-01-01T00:00:00Z\"}}";

    private static string PresetLine(int i) =>
        $"{{\"Id\":\"{Guid.NewGuid()}\",\"Name\":\"preset {i}\",\"BlockType\":\"hero\",\"Props\":{{}},\"UpdatedAt\":\"2026-01-01T00:00:00+00:00\"}}";

    /// <summary>An archive of <paramref name="handle"/> as the export writes one: two presets and three redirects, five rows.</summary>
    private Archive NewArchive(string? handle = null, string tenantName = "Imported tenant")
    {
        handle = Track(handle ?? NewHandle());
        var file = $"{handle}.tenant-export.zip";
        var inventory = Host.Services.GetRequiredService<TenantDocumentWalker>().Inventory();
        var content = new[]
        {
            (typeof(BlockPreset), Enumerable.Range(0, 2).Select(PresetLine).ToList()),
            (typeof(UrlRedirect), Enumerable.Range(0, 3).Select(i => RedirectLine(handle, i)).ToList()),
        };
        var entries = new List<(string Path, byte[] Data)>();
        var listed = new JsonArray();
        foreach (var (type, lines) in content)
        {
            var source = inventory.Sources.Single(s => s.DocumentType == type);
            var data = Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n")));
            var path = $"data/{TenantExportPaths.SourceFolder(source.Name)}/part-0001.ndjson";
            entries.Add((path, data));
            listed.Add(new JsonObject
            {
                ["name"] = source.Name,
                ["documentType"] = type.FullName,
                ["keyKind"] = source.Key.ToString(),
                ["mode"] = inventory.ExportPolicyOf(source)!.Mode.ToString(),
                ["rows"] = lines.Count,
                ["parts"] = new JsonArray(new JsonObject { ["path"] = path, ["rows"] = lines.Count, ["bytes"] = data.Length, ["sha256"] = Sha(data) }),
            });
        }

        var manifest = new JsonObject
        {
            ["format"] = TenantExportArchive.Format,
            ["formatVersion"] = TenantExportArchive.FormatVersion,
            ["coreVersion"] = barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion(),
            ["tenant"] = new JsonObject { ["handle"] = handle, ["name"] = tenantName, ["status"] = "Suspended", ["partitionId"] = handle },
            ["consistent"] = true,
            ["includesAudit"] = false,
            ["sources"] = listed,
            ["notExported"] = new JsonArray(),
            ["files"] = new JsonObject { ["count"] = 0, ["bytes"] = 0, ["missingCount"] = 0 },
            ["entries"] = new JsonArray([.. entries.Select(e => (JsonNode)new JsonObject
            {
                ["path"] = e.Path, ["bytes"] = e.Data.Length, ["sha256"] = Sha(e.Data),
            })]),
        };

        var target = Path.Combine(ImportDir, file);
        using (var stream = File.Create(target))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var (path, data) in entries)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(data);
            }

            using var manifestEntry = zip.CreateEntry("manifest.json").Open();
            manifestEntry.Write(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
        }

        return new Archive(handle, file, target);
    }

    // ---------------------------------------------------------------- clients and calls

    private async Task<HttpClient> PlatformAsync()
    {
        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("SuperAdmin"));
        return client;
    }

    private async Task<HttpClient> RoleAsync(string role)
    {
        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync(role));
        return client;
    }

    /// <summary>A SuperAdmin of one active tenant and nothing else: the role is not a platform role.</summary>
    private async Task<HttpClient> MemberOnlySuperAdminAsync(string slug)
    {
        var userId = Guid.NewGuid();
        _users.Add(userId);
        await using (var session = Store.LightweightSession())
        {
            session.Store(new User { Id = userId, Username = $"ro-{userId:n}"[..14], Email = $"ro-{userId:n}@example.com", RoleIds = [] });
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

    /// <summary>A second platform administrator: a stored user holding SuperAdmin globally, with its own id.</summary>
    private async Task<(HttpClient Client, Guid Id)> SecondAdminAsync()
    {
        var userId = Guid.NewGuid();
        _users.Add(userId);
        await using (var session = Store.LightweightSession())
        {
            session.Store(new User
            {
                Id = userId, Username = $"ro-{userId:n}"[..14], Email = $"ro-{userId:n}@example.com", RoleIds = [SystemRoles.SuperAdminRoleId],
            });
            await session.SaveChangesAsync(Ct);
        }

        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _fixture.CreateToken(["SuperAdmin"], userId.ToString()));
        return (client, userId);
    }

    private sealed record Answer(HttpStatusCode Status, JsonElement Body, string Text);

    private static async Task<Answer> SendAsync(HttpClient client, HttpMethod method, string url, object? body = null, string? key = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        var response = await client.SendAsync(request, Ct).WaitAsync(Bound, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        var json = text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default;
        return new Answer(response.StatusCode, json, text);
    }

    private static Task<Answer> StartAsync(HttpClient client, string handle, string file, bool? enableWorkflows = null, string? key = null) =>
        SendAsync(client, HttpMethod.Post, string.Format(StartRoute, handle), new { file, enableWorkflows }, key);

    private static Task<Answer> GetAsync(HttpClient client, string handle, Guid id) =>
        SendAsync(client, HttpMethod.Get, string.Format(OneRoute, handle, id));

    private static Task<Answer> DeleteAsync(HttpClient client, string handle, Guid id) =>
        SendAsync(client, HttpMethod.Delete, string.Format(OneRoute, handle, id));

    private async Task<(Archive Archive, Guid JobId)> StartedAsync(HttpClient client, string? handle = null)
    {
        var archive = NewArchive(handle);
        var started = await StartAsync(client, archive.Handle, archive.File);
        started.Status.Should().Be(HttpStatusCode.Accepted, started.Text);
        return (archive, started.Body.GetProperty("id").GetGuid());
    }

    // ---------------------------------------------------------------- reads and writes

    private Task<TenantImportJob?> JobAsync(string handle, Guid id) => Service.FindAsync(handle, id, Ct);

    private async Task<Tenant?> TenantOfAsync(string handle)
    {
        await using var session = Store.QuerySession();
        return await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == handle, Ct);
    }

    private async Task<int> JobCountAsync(string handle)
    {
        await using var session = Store.QuerySession(handle);
        return await session.Query<TenantImportJob>().CountAsync(Ct);
    }

    private async Task<int> AuditAsync(string handle, string action)
    {
        await using var session = Store.QuerySession();
        return await session.Query<AuditEvent>().CountAsync(a => a.Action == action && a.TargetId == handle, Ct);
    }

    private async Task<int> QueuedRunsAsync(string handle, Guid jobId)
    {
        await using var session = Store.QuerySession(handle);
        return await session.Query<barakoCMS.Models.JobRecord>()
            .CountAsync(r => r.CommandType.Contains("TenantImportCommand") && r.CommandJson.Contains(jobId.ToString()), Ct);
    }

    private async Task WriteJobAsync(string handle, Guid id, Action<TenantImportJob> change)
    {
        await using var session = Store.LightweightSession(handle);
        var job = (await session.LoadAsync<TenantImportJob>(id, Ct))!;
        change(job);
        session.Store(job);
        await session.SaveChangesAsync(Ct);
    }

    private async Task StoreTenantAsync(Tenant tenant)
    {
        await using var session = Store.LightweightSession();
        session.Store(tenant);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>Nothing of the handle was claimed: no tenant row, no job and no <c>tenant.import.requested</c> row.</summary>
    private async Task AssertNothingClaimedAsync(string handle)
    {
        (await TenantOfAsync(handle)).Should().BeNull("a refused start claims nothing");
        (await JobCountAsync(handle)).Should().Be(0);
        (await AuditAsync(handle, TenantImportRunner.RequestedAction)).Should().Be(0);
    }

    // ---------------------------------------------------------------- start

    [Fact]
    public async Task A_start_claims_the_handle_suspended_stores_the_job_and_answers_202()
    {
        var archive = NewArchive(tenantName: "Acme Co");
        var client = await PlatformAsync();

        var started = await StartAsync(client, archive.Handle, archive.File, enableWorkflows: true);

        started.Status.Should().Be(HttpStatusCode.Accepted, started.Text);
        var id = started.Body.GetProperty("id").GetGuid();
        started.Body.GetProperty("handle").GetString().Should().Be(archive.Handle);
        started.Body.GetProperty("state").GetString().Should().Be("Queued");
        started.Body.GetProperty("phase").GetString().Should().Be("Verify");
        started.Body.GetProperty("file").GetString().Should().Be(archive.File);
        started.Body.GetProperty("enableWorkflows").GetBoolean().Should().BeTrue();
        started.Body.GetProperty("rowsDone").GetInt64().Should().Be(0);
        started.Body.GetProperty("rowsTotal").GetInt64().Should().Be(5);
        var sources = started.Body.GetProperty("sources").EnumerateArray().ToList();
        sources.Should().HaveCount(2);
        sources.Select(s => s.GetProperty("name").GetString()).Should().Contain([typeof(BlockPreset).FullName, typeof(UrlRedirect).FullName]);
        started.Text.Should().NotContain(_root, "no path on disk is answered");

        var tenant = await TenantOfAsync(archive.Handle);
        tenant.Should().NotBeNull();
        tenant!.Status.Should().Be(TenantStatus.Suspended, "nothing serves the claimed handle until the job completes");
        tenant.Name.Should().Be("Acme Co");
        var job = await JobAsync(archive.Handle, id);
        job.Should().NotBeNull();
        job!.State.Should().Be(TenantImportState.Queued);
        job.TenantRowId.Should().Be(tenant.Id);
        job.EnableWorkflows.Should().BeTrue();
        job.RequestedBy.Should().NotBe(Guid.Empty);
        job.ManifestSha256.Should().NotBeNullOrEmpty();
        job.ArchiveBytes.Should().Be(new FileInfo(archive.Path).Length);
        (await AuditAsync(archive.Handle, TenantImportRunner.RequestedAction)).Should().Be(1);
    }

    [Fact]
    public async Task A_start_for_an_archive_the_check_refuses_is_409_with_the_plan_and_claims_nothing()
    {
        var archive = NewArchive();
        var other = Track(NewHandle());
        var client = await PlatformAsync();

        var refused = await StartAsync(client, other, archive.File);

        refused.Status.Should().Be(HttpStatusCode.Conflict, refused.Text);
        refused.Body.GetProperty("canImport").GetBoolean().Should().BeFalse();
        refused.Body.GetProperty("handle").GetProperty("matchesPath").GetBoolean().Should().BeFalse();
        var refusals = refused.Body.GetProperty("refusals").EnumerateArray().ToList();
        refusals.Should().NotBeEmpty("the body is the plan, so every refusal shows");
        await AssertNothingClaimedAsync(other);
    }

    [Fact]
    public async Task A_taken_a_being_erased_and_an_unconfigured_handle_are_409_and_claim_nothing()
    {
        var client = await PlatformAsync();
        var taken = NewArchive();
        var held = new Tenant { Id = Guid.NewGuid(), Slug = taken.Handle, Name = "here", Status = TenantStatus.Active };
        await StoreTenantAsync(held);
        var erasing = NewArchive();
        await StoreTenantAsync(new Tenant { Id = Guid.NewGuid(), Slug = erasing.Handle, Name = "going", Status = TenantStatus.Suspended, Erasure = new TenantErasure() });

        var takenAnswer = await StartAsync(client, taken.Handle, taken.File);
        var erasingAnswer = await StartAsync(client, erasing.Handle, erasing.File);

        takenAnswer.Status.Should().Be(HttpStatusCode.Conflict, takenAnswer.Text);
        takenAnswer.Body.GetProperty("handle").GetProperty("state").GetString().Should().Be("Taken");
        erasingAnswer.Status.Should().Be(HttpStatusCode.Conflict, erasingAnswer.Text);
        erasingAnswer.Body.GetProperty("handle").GetProperty("state").GetString().Should().Be("BeingErased");
        (await JobCountAsync(taken.Handle)).Should().Be(0);
        (await JobCountAsync(erasing.Handle)).Should().Be(0);
        (await TenantOfAsync(taken.Handle))!.Status.Should().Be(TenantStatus.Active, "a taken handle is left as it was");
        (await TenantOfAsync(taken.Handle))!.Id.Should().Be(held.Id);

        var free = NewArchive();
        Config["Tenants:Import:Directory"] = "";
        try
        {
            var unconfigured = await StartAsync(client, free.Handle, free.File);
            unconfigured.Status.Should().Be(HttpStatusCode.Conflict);
            unconfigured.Text.Should().Contain("not configured");
        }
        finally
        {
            Config["Tenants:Import:Directory"] = ImportDir;
        }

        await AssertNothingClaimedAsync(free.Handle);
    }

    [Fact]
    public async Task An_erased_tombstone_is_replaced_by_the_claim_and_keeps_its_row_id()
    {
        var archive = NewArchive(tenantName: "Reborn");
        var tombstone = new Tenant
        {
            Id = Guid.NewGuid(), Slug = archive.Handle, Name = "gone", Status = TenantStatus.Erased, Erasure = new TenantErasure { CompletedAt = DateTime.UtcNow },
        };
        await StoreTenantAsync(tombstone);
        var client = await PlatformAsync();

        var started = await StartAsync(client, archive.Handle, archive.File);

        started.Status.Should().Be(HttpStatusCode.Accepted, started.Text);
        var row = await TenantOfAsync(archive.Handle);
        row!.Id.Should().Be(tombstone.Id, "the claim writes over the tombstone and keeps its id");
        row.Status.Should().Be(TenantStatus.Suspended);
        row.Erasure.Should().BeNull();
        row.Name.Should().Be("Reborn");
    }

    [Fact]
    public async Task A_start_with_a_bad_file_name_a_missing_file_and_a_link_is_400_or_404_and_claims_nothing()
    {
        var handle = Track(NewHandle());
        var client = await PlatformAsync();
        foreach (var bad in new[] { "../x.zip", "a/b.zip", "x.txt", "", ".zip" })
        {
            (await StartAsync(client, handle, bad)).Status.Should().Be(HttpStatusCode.BadRequest, $"'{bad}' is not a bare .zip name");
        }

        (await StartAsync(client, handle, "missing.zip")).Status.Should().Be(HttpStatusCode.NotFound);
        var archive = NewArchive();
        var outside = Path.Combine(_root, "outside.zip");
        File.Copy(archive.Path, outside);
        File.CreateSymbolicLink(Path.Combine(ImportDir, "link.zip"), outside);
        var linked = await StartAsync(client, handle, "link.zip");
        linked.Status.Should().Be(HttpStatusCode.BadRequest);
        linked.Text.Should().NotContain(_root);

        await AssertNothingClaimedAsync(handle);
    }

    [Fact]
    public async Task While_the_writer_is_not_available_the_start_is_409_and_claims_nothing()
    {
        _writer.Available = false;
        var archive = NewArchive();
        var client = await PlatformAsync();

        var refused = await StartAsync(client, archive.Handle, archive.File);

        refused.Status.Should().Be(HttpStatusCode.Conflict, refused.Text);
        refused.Text.Should().Contain(TenantImportMessages.NotAvailable);
        await AssertNothingClaimedAsync(archive.Handle);

        _writer.Available = true;
        (await StartAsync(client, archive.Handle, archive.File)).Status.Should().Be(HttpStatusCode.Accepted, "the gate was the only refusal");
    }

    [Fact]
    public async Task The_writer_a_production_host_registers_is_available_so_its_start_is_202_and_claims_the_handle()
    {
        _productionWriter = true;
        var archive = NewArchive();
        var client = await PlatformAsync();

        Host.Services.GetRequiredService<ITenantImportWriter>().Should().BeOfType<TenantImportRowWriter>();
        Host.Services.GetRequiredService<ITenantImportWriter>().Available.Should().BeTrue();
        var started = await StartAsync(client, archive.Handle, archive.File);

        started.Status.Should().Be(HttpStatusCode.Accepted, started.Text);
        started.Text.Should().NotContain(TenantImportMessages.NotAvailable);
        (await TenantOfAsync(archive.Handle))!.Status.Should().Be(TenantStatus.Suspended);
        (await JobCountAsync(archive.Handle)).Should().Be(1);
    }

    [Fact]
    public async Task A_start_is_409_on_a_deployment_that_cannot_erase_and_claims_nothing()
    {
        With("Erasure:Mode", "None");
        With("Erasure:AcknowledgeNoErasure", "true");
        var archive = NewArchive();
        var client = await PlatformAsync();

        var refused = await StartAsync(client, archive.Handle, archive.File);

        refused.Status.Should().Be(HttpStatusCode.Conflict, refused.Text);
        refused.Text.Should().Contain(TenantImportMessages.CannotEraseLead, "the sentence says why an import is refused and not that an erase was tried");
        refused.Text.Should().Contain("Erasure:Mode=None", "a failed import is recovered by an erase, which this deployment would refuse");
        await AssertNothingClaimedAsync(archive.Handle);
    }

    [Fact]
    public async Task A_start_is_409_when_a_place_that_can_hold_rows_is_unknown_and_claims_nothing()
    {
        _filesCannotErase = true;
        var archive = NewArchive();
        var client = await PlatformAsync();

        var refused = await StartAsync(client, archive.Handle, archive.File);

        refused.Status.Should().Be(HttpStatusCode.Conflict, refused.Text);
        refused.Text.Should().Contain("a place that can hold its rows is unknown", "the mode is not None, so only the places can refuse");
        refused.Text.Should().Contain(nameof(FilesThatCannotErase));
        await AssertNothingClaimedAsync(archive.Handle);
    }

    [Fact]
    public async Task A_start_is_409_while_the_erase_lock_of_the_handle_is_held_and_claims_nothing()
    {
        var archive = NewArchive();
        var client = await PlatformAsync();

        await using (var held = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(archive.Handle), Ct))
        {
            held.Should().NotBeNull();

            var refused = await StartAsync(client, archive.Handle, archive.File);

            refused.Status.Should().Be(HttpStatusCode.Conflict, refused.Text);
            refused.Text.Should().Contain("in use by an erase");
            await AssertNothingClaimedAsync(archive.Handle);
        }

        (await StartAsync(client, archive.Handle, archive.File)).Status.Should().Be(HttpStatusCode.Accepted, "the lock is the only thing that stopped it");
    }

    // ---------------------------------------------------------------- the claim under the locks

    private async Task<TenantImportPlanned> PlannedAsync(Archive archive)
    {
        await using var registry = Store.QuerySession();
        var state = await TenantImportAccess.StateOfAsync(registry, archive.Handle, Ct);
        var planned = await TenantImportPlans.PlanAsync(
            archive.Path, archive.Handle, state, TenantExportOptions.From(Config), Host.Services.GetRequiredService<TenantDocumentWalker>(), Ct);
        planned.Accepted.Should().BeTrue("the archive is a good one and the handle is free");
        return planned;
    }

    [Theory]
    [InlineData("Taken")]
    [InlineData("BeingErased")]
    public async Task A_claim_that_finds_a_tenant_or_an_erase_under_the_locks_makes_no_job_and_says_which(string kind)
    {
        var archive = NewArchive();
        var planned = await PlannedAsync(archive);
        var row = new Tenant { Id = Guid.NewGuid(), Slug = archive.Handle, Name = "here", Status = TenantStatus.Suspended };
        if (kind == "BeingErased")
        {
            row.Erasure = new TenantErasure();
        }

        await StoreTenantAsync(row);

        var created = await Service.CreateAsync(archive.Handle, archive.File, false, planned, Guid.NewGuid(), "someone", Ct);

        created.Kind.ToString().Should().Be(kind);
        created.Job.Should().BeNull();
        (await JobCountAsync(archive.Handle)).Should().Be(0);
        (await AuditAsync(archive.Handle, TenantImportRunner.RequestedAction)).Should().Be(0);
        (await TenantOfAsync(archive.Handle))!.Id.Should().Be(row.Id, "the row that was there is left alone");
    }

    [Fact]
    public async Task A_claim_that_loses_the_handle_to_a_tenant_stored_before_its_save_is_taken_and_makes_no_job()
    {
        var archive = NewArchive();
        var planned = await PlannedAsync(archive);
        var winner = new Tenant { Id = Guid.NewGuid(), Slug = archive.Handle, Name = "first", Status = TenantStatus.Active };
        Service.BeforeCreateSave = () => StoreTenantAsync(winner);

        var created = await Service.CreateAsync(archive.Handle, archive.File, false, planned, Guid.NewGuid(), "someone", Ct);

        created.Kind.Should().Be(TenantImportCreateKind.Taken, "the unique index on the handle settled the race");
        created.Job.Should().BeNull();
        (await JobCountAsync(archive.Handle)).Should().Be(0);
        (await AuditAsync(archive.Handle, TenantImportRunner.RequestedAction)).Should().Be(0, "the audit row went with the claim");
        (await TenantOfAsync(archive.Handle))!.Id.Should().Be(winner.Id);
    }

    [Fact]
    public async Task The_job_and_its_requested_audit_row_are_written_by_one_transaction()
    {
        var client = await PlatformAsync();
        var (archive, jobId) = await StartedAsync(client);

        await using var connection = new Npgsql.NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand(
            "select (select xmin::text from public.mt_doc_tenant_import_jobs where id = @job) = (select xmin::text from public.mt_doc_audit_events where id = @audit)",
            connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("audit", TenantImportRunner.AuditId(jobId, TenantImportRunner.RequestedAction));
        var sameTransaction = await command.ExecuteScalarAsync(Ct);

        sameTransaction.Should().Be(true, "a second save after the claim would give the audit row its own transaction id");
    }

    // ---------------------------------------------------------------- one at a time, locks

    [Fact]
    public async Task A_held_start_lock_is_409_with_its_sentence()
    {
        var archive = NewArchive();
        var client = await PlatformAsync();

        await using (var held = await AdvisoryLease.AcquireAsync(Store, TenantImportStarter.StartLockKey, Ct))
        {
            held.Should().NotBeNull();

            var refused = await StartAsync(client, archive.Handle, archive.File);

            refused.Status.Should().Be(HttpStatusCode.Conflict, refused.Text);
            refused.Text.Should().Contain(TenantImportMessages.StartBusy);
            await AssertNothingClaimedAsync(archive.Handle);
        }

        (await StartAsync(client, archive.Handle, archive.File)).Status.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task A_start_behind_a_pooler_is_409_with_the_pooler_sentence()
    {
        var archive = NewArchive();
        var client = await PlatformAsync();
        AdvisoryLease.ForcePoolerSuspected = true;
        try
        {
            var refused = await StartAsync(client, archive.Handle, archive.File);

            refused.Status.Should().Be(HttpStatusCode.Conflict, refused.Text);
            refused.Text.Should().Contain("pooler in transaction mode");
        }
        finally
        {
            AdvisoryLease.ForcePoolerSuspected = null;
        }

        await AssertNothingClaimedAsync(archive.Handle);
    }

    /// <summary>Holds one start inside its claim, after the locks are taken and before the save, until released.</summary>
    private sealed class Pause
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _used;

        public async Task HookAsync()
        {
            if (Interlocked.Exchange(ref _used, 1) == 1)
            {
                return;
            }

            _entered.TrySetResult();
            await _release.Task;
        }

        public void Release() => _release.TrySetResult();

        public Task Entered => _entered.Task;
    }

    /// <summary>Starts an import and waits until it is inside its claim, holding both locks. The caller releases the pause.</summary>
    private async Task<Task<Answer>> StartPausedAsync(Pause pause, HttpClient client, Archive archive)
    {
        Service.BeforeCreateSave = pause.HookAsync;
        var first = StartAsync(client, archive.Handle, archive.File);
        var done = await Task.WhenAny(pause.Entered, first).WaitAsync(Bound, Ct);
        done.Should().BeSameAs(pause.Entered, first.IsCompleted ? (await first).Text : "the start reaches its claim");
        return first;
    }

    [Fact]
    public async Task Two_starts_of_one_handle_at_once_make_one_claim_and_one_job()
    {
        var archive = NewArchive();
        var client = await PlatformAsync();
        var pause = new Pause();
        var first = await StartPausedAsync(pause, client, archive);
        try
        {
            var second = await StartAsync(client, archive.Handle, archive.File);

            second.Status.Should().Be(HttpStatusCode.Conflict, second.Text);
        }
        finally
        {
            pause.Release();
        }

        (await first).Status.Should().Be(HttpStatusCode.Accepted);
        (await JobCountAsync(archive.Handle)).Should().Be(1);
        (await AuditAsync(archive.Handle, TenantImportRunner.RequestedAction)).Should().Be(1);
    }

    [Fact]
    public async Task Two_starts_for_two_handles_at_once_make_one_job()
    {
        var archive = NewArchive();
        var other = NewArchive();
        var client = await PlatformAsync();
        var pause = new Pause();
        var first = await StartPausedAsync(pause, client, archive);
        try
        {
            var second = await StartAsync(client, other.Handle, other.File);

            second.Status.Should().Be(HttpStatusCode.Conflict, "the first start holds the deployment's start lock until its claim has committed");
            second.Text.Should().Contain(TenantImportMessages.StartBusy);
        }
        finally
        {
            pause.Release();
        }

        (await first).Status.Should().Be(HttpStatusCode.Accepted);
        (await JobCountAsync(archive.Handle)).Should().Be(1);
        await AssertNothingClaimedAsync(other.Handle);
    }

    [Fact]
    public async Task A_create_and_a_start_for_one_erased_handle_at_once_leave_one_owner_and_no_active_tenant_with_a_running_job()
    {
        var archive = NewArchive();
        var tombstone = new Tenant
        {
            Id = Guid.NewGuid(), Slug = archive.Handle, Name = "gone", Status = TenantStatus.Erased, Erasure = new TenantErasure { CompletedAt = DateTime.UtcNow },
        };
        await StoreTenantAsync(tombstone);
        var client = await PlatformAsync();
        var pause = new Pause();
        var start = await StartPausedAsync(pause, client, archive);
        try
        {
            var create = await SendAsync(client, HttpMethod.Post, "/api/tenants", new { handle = archive.Handle, name = "Racer" });

            create.Status.Should().Be(HttpStatusCode.Conflict, create.Text);
            (await TenantOfAsync(archive.Handle))!.Status.Should().Be(TenantStatus.Erased, "the create did not write over the tombstone while the start held the lock");
        }
        finally
        {
            pause.Release();
        }

        (await start).Status.Should().Be(HttpStatusCode.Accepted);
        var row = await TenantOfAsync(archive.Handle);
        row!.Status.Should().Be(TenantStatus.Suspended);
        row.Name.Should().Be("Imported tenant", "the claim is the one owner");
        (await JobCountAsync(archive.Handle)).Should().Be(1);
    }

    [Fact]
    public async Task A_second_import_is_refused_while_one_is_queued_or_running_and_the_409_names_its_handle_and_job()
    {
        var client = await PlatformAsync();
        var (first, jobId) = await StartedAsync(client);
        var second = NewArchive();

        var queued = await StartAsync(client, second.Handle, second.File);

        queued.Status.Should().Be(HttpStatusCode.Conflict, queued.Text);
        queued.Text.Should().Contain($"(handle {first.Handle}, job {jobId})", "the sentence names the job, apart from the cancel address that repeats its id");

        await WriteJobAsync(first.Handle, jobId, j => j.State = TenantImportState.Running);
        var running = await StartAsync(client, second.Handle, second.File);

        running.Status.Should().Be(HttpStatusCode.Conflict, running.Text);
        running.Text.Should().Contain($"(handle {first.Handle}, job {jobId})");
        await AssertNothingClaimedAsync(second.Handle);

        await WriteJobAsync(first.Handle, jobId, j => j.State = TenantImportState.Failed);
        (await StartAsync(client, second.Handle, second.File)).Status.Should().Be(HttpStatusCode.Accepted, "a failed job no longer holds the slot");
    }

    [Fact]
    public async Task A_start_with_the_same_idempotency_key_runs_again_and_answers_409_taken()
    {
        var archive = NewArchive();
        var client = await PlatformAsync();
        var key = Guid.NewGuid().ToString("N");

        var first = await StartAsync(client, archive.Handle, archive.File, key: key);
        var second = await StartAsync(client, archive.Handle, archive.File, key: key);

        first.Status.Should().Be(HttpStatusCode.Accepted, first.Text);
        second.Status.Should().Be(HttpStatusCode.Conflict, "a used key is answered 409 and not with a stored copy of the 202");
        second.Text.Should().NotContain(first.Body.GetProperty("id").GetGuid().ToString());
        (await JobCountAsync(archive.Handle)).Should().Be(1);
    }

    // ---------------------------------------------------------------- read

    [Fact]
    public async Task Get_answers_the_job_and_the_id_of_another_handles_job_is_404()
    {
        var client = await PlatformAsync();
        var (archive, jobId) = await StartedAsync(client);
        var other = NewArchive();
        await StoreTenantAsync(new Tenant { Id = Guid.NewGuid(), Slug = other.Handle, Name = "other", Status = TenantStatus.Suspended });
        await WriteJobAsync(archive.Handle, jobId, j =>
        {
            j.State = TenantImportState.Running;
            j.Phase = TenantImportPhase.Write;
            j.Message = TenantImportMessages.Retrying;
            j.Sources[0].Done = 2;
            j.Sources[0].PartsDone = 1;
            j.Sources[0].SkippedRunning = 3;
            j.Warnings["entriesWithoutType"] = 4;
            j.WillSkip.Add(new TenantImportSkip { Source = "Some.Skipped.Source", Rows = 7, Reason = "not imported by this version" });
        });

        var read = await GetAsync(client, archive.Handle, jobId);

        read.Status.Should().Be(HttpStatusCode.OK, read.Text);
        read.Body.GetProperty("id").GetGuid().Should().Be(jobId);
        read.Body.GetProperty("state").GetString().Should().Be("Running");
        read.Body.GetProperty("phase").GetString().Should().Be("Write");
        read.Body.GetProperty("message").GetString().Should().Be(TenantImportMessages.Retrying);
        read.Body.GetProperty("rowsDone").GetInt64().Should().Be(2);
        read.Body.GetProperty("rowsTotal").GetInt64().Should().Be(5);
        read.Body.GetProperty("consistent").GetBoolean().Should().BeTrue();
        var done = read.Body.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("done").GetInt64() == 2);
        done.GetProperty("partsDone").GetInt32().Should().Be(1);
        done.GetProperty("partsTotal").GetInt32().Should().Be(1);
        var name = done.GetProperty("name").GetString()!;
        read.Body.GetProperty("skippedRunning").GetProperty(name).GetInt64().Should().Be(3);
        read.Body.GetProperty("warnings").GetProperty("entriesWithoutType").GetInt64().Should().Be(4);
        var skipped = read.Body.GetProperty("willSkip").EnumerateArray().ToList();
        skipped.Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be("not imported by this version");
        read.Text.Should().NotContain(_root, "no path on disk is answered");

        (await GetAsync(client, other.Handle, jobId)).Status.Should().Be(HttpStatusCode.NotFound, "the job is read from the partition of the handle in the route");
        (await GetAsync(client, archive.Handle, Guid.NewGuid())).Status.Should().Be(HttpStatusCode.NotFound);
        (await DeleteAsync(client, other.Handle, jobId)).Status.Should().Be(HttpStatusCode.NotFound, "another handle's route cannot cancel the job");
        (await JobAsync(archive.Handle, jobId))!.State.Should().Be(TenantImportState.Running);
    }

    // ---------------------------------------------------------------- cancel

    [Fact]
    public async Task A_delete_cancels_a_queued_or_running_job_and_a_queued_job_with_no_queue_record_and_frees_the_slot()
    {
        var client = await PlatformAsync();
        var (first, firstId) = await StartedAsync(client);
        (await QueuedRunsAsync(first.Handle, firstId)).Should().Be(0, "the queue is off for these jobs, so this one has no queue record");
        var second = NewArchive();
        (await StartAsync(client, second.Handle, second.File)).Status.Should().Be(HttpStatusCode.Conflict, "the first job holds the one slot");

        var cancelled = await DeleteAsync(client, first.Handle, firstId);

        cancelled.Status.Should().Be(HttpStatusCode.OK, cancelled.Text);
        cancelled.Body.GetProperty("state").GetString().Should().Be("Cancelled");
        cancelled.Body.GetProperty("message").GetString().Should().Be(TenantImportMessages.Stopped(TenantImportMessages.Cancelled));
        cancelled.Body.GetProperty("finishedAt").ValueKind.Should().Be(JsonValueKind.String);
        var stored = await JobAsync(first.Handle, firstId);
        stored!.State.Should().Be(TenantImportState.Cancelled);
        stored.FinishedAt.Should().NotBeNull();
        (await TenantOfAsync(first.Handle))!.Status.Should().Be(TenantStatus.Suspended, "a cancel leaves the handle Suspended with what was written");

        var next = await StartAsync(client, second.Handle, second.File);

        next.Status.Should().Be(HttpStatusCode.Accepted, "the cancel freed the slot");

        var secondId = next.Body.GetProperty("id").GetGuid();
        await WriteJobAsync(second.Handle, secondId, j => j.State = TenantImportState.Running);
        var runningCancel = await DeleteAsync(client, second.Handle, secondId);
        runningCancel.Status.Should().Be(HttpStatusCode.OK, runningCancel.Text);
        runningCancel.Body.GetProperty("state").GetString().Should().Be("Cancelled");
    }

    [Theory]
    [InlineData("Completed")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task A_delete_of_a_finished_job_is_409_and_keeps_its_record(string stateName)
    {
        var state = Enum.Parse<TenantImportState>(stateName);
        var client = await PlatformAsync();
        var (archive, jobId) = await StartedAsync(client);
        await WriteJobAsync(archive.Handle, jobId, j =>
        {
            j.State = state;
            j.Message = "kept";
            j.FinishedAt = DateTimeOffset.UtcNow;
        });
        var before = (await JobAsync(archive.Handle, jobId))!;

        var refused = await DeleteAsync(client, archive.Handle, jobId);

        refused.Status.Should().Be(HttpStatusCode.Conflict, refused.Text);
        refused.Text.Should().Contain(TenantImportMessages.Finished);
        var after = (await JobAsync(archive.Handle, jobId))!;
        after.State.Should().Be(state);
        after.Message.Should().Be("kept");
        after.UpdatedAt.Should().Be(before.UpdatedAt, "a finished job's record is not written");
        (await AuditAsync(archive.Handle, TenantImportRunner.CancelledAction)).Should().Be(0);
    }

    [Fact]
    public async Task A_cancel_that_meets_a_write_of_the_job_reads_it_again_and_cancels_over_it_and_gives_up_after_five_reads()
    {
        var client = await PlatformAsync();
        var (archive, jobId) = await StartedAsync(client);
        var calls = 0;
        Service.BeforeCancelSave = async () =>
        {
            calls++;
            if (calls == 1)
            {
                await WriteJobAsync(archive.Handle, jobId, j => j.UpdatedAt = j.UpdatedAt.AddSeconds(1));
            }
        };

        var cancelled = await DeleteAsync(client, archive.Handle, jobId);

        cancelled.Status.Should().Be(HttpStatusCode.OK, cancelled.Text);
        calls.Should().Be(2, "the first save lost to the write and the job was read again");
        (await JobAsync(archive.Handle, jobId))!.State.Should().Be(TenantImportState.Cancelled);
        (await AuditAsync(archive.Handle, TenantImportRunner.CancelledAction)).Should().Be(1);

        var (busyArchive, busyId) = await StartedAsync(client);
        calls = 0;
        Service.BeforeCancelSave = async () =>
        {
            calls++;
            await WriteJobAsync(busyArchive.Handle, busyId, j => j.UpdatedAt = j.UpdatedAt.AddSeconds(1));
        };

        var busy = await DeleteAsync(client, busyArchive.Handle, busyId);

        busy.Status.Should().Be(HttpStatusCode.Conflict, busy.Text);
        busy.Text.Should().Contain(TenantImportMessages.CancelBusy);
        calls.Should().Be(5);
        (await JobAsync(busyArchive.Handle, busyId))!.State.Should().Be(TenantImportState.Queued, "a cancel that never landed changes nothing");
        (await AuditAsync(busyArchive.Handle, TenantImportRunner.CancelledAction)).Should().Be(0);
    }

    [Fact]
    public async Task Two_cancels_of_one_job_at_once_give_one_200_and_one_409_and_one_audit_row()
    {
        var client = await PlatformAsync();
        var (archive, jobId) = await StartedAsync(client);
        var staged = 0;
        var bothStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Service.BeforeCancelSave = async () =>
        {
            if (Interlocked.Increment(ref staged) == 2)
            {
                bothStaged.TrySetResult();
            }

            await bothStaged.Task.WaitAsync(Bound, Ct);
        };

        var answers = await Task.WhenAll(DeleteAsync(client, archive.Handle, jobId), DeleteAsync(client, archive.Handle, jobId)).WaitAsync(Bound, Ct);

        answers.Select(a => a.Status).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict], string.Join(" | ", answers.Select(a => a.Text)));
        answers.Single(a => a.Status == HttpStatusCode.Conflict).Text.Should().Contain(TenantImportMessages.Finished, "the loser reads the job again and finds it cancelled");
        (await JobAsync(archive.Handle, jobId))!.State.Should().Be(TenantImportState.Cancelled);
        (await AuditAsync(archive.Handle, TenantImportRunner.CancelledAction)).Should().Be(1);
    }

    [Fact]
    public async Task A_cancel_by_another_administrator_is_audited_as_that_administrator_and_keeps_the_requester_in_the_metadata()
    {
        var starter = await PlatformAsync();
        var (archive, jobId) = await StartedAsync(starter);
        var (canceller, cancellerId) = await SecondAdminAsync();
        var requester = (await JobAsync(archive.Handle, jobId))!.RequestedBy;
        cancellerId.Should().NotBe(requester);

        (await DeleteAsync(canceller, archive.Handle, jobId)).Status.Should().Be(HttpStatusCode.OK);

        await using var session = Store.QuerySession();
        var rows = await session.Query<AuditEvent>()
            .Where(a => a.TargetType == TenantImportRunner.AuditTarget && a.TargetId == archive.Handle).ToListAsync(Ct);
        rows.Should().HaveCount(2);
        var requested = rows.Single(r => r.Action == TenantImportRunner.RequestedAction);
        var cancelled = rows.Single(r => r.Action == TenantImportRunner.CancelledAction);
        cancelled.ActorUserId.Should().Be(cancellerId, "the row says who cancelled");
        requested.ActorUserId.Should().Be(requester);
        cancelled.Metadata!["requestedBy"].ToString().Should().Be(requester.ToString());
    }

    // ---------------------------------------------------------------- who

    [Fact]
    public async Task The_three_routes_are_401_anonymous_403_for_a_tenant_admin_and_a_superadmin_member_only_400_for_default_and_200_or_202_for_manage_tenants()
    {
        var platform = await PlatformAsync();
        var (archive, jobId) = await StartedAsync(platform);
        var home = Track(NewHandle());
        await StoreTenantAsync(new Tenant { Id = Guid.NewGuid(), Slug = home, Name = "home", Status = TenantStatus.Active });
        var refused = new List<(string Who, HttpClient Client, HttpStatusCode Expected)>
        {
            ("anonymous", Host.CreateClient(), HttpStatusCode.Unauthorized),
            ("tenant admin", await RoleAsync("Admin"), HttpStatusCode.Forbidden),
            ("superadmin member", await MemberOnlySuperAdminAsync(home), HttpStatusCode.Forbidden),
        };

        foreach (var (who, client, expected) in refused)
        {
            (await StartAsync(client, archive.Handle, archive.File)).Status.Should().Be(expected, $"{who} starting");
            (await GetAsync(client, archive.Handle, jobId)).Status.Should().Be(expected, $"{who} reading");
            (await DeleteAsync(client, archive.Handle, jobId)).Status.Should().Be(expected, $"{who} cancelling");
        }

        var member = await DeleteAsync(refused[2].Client, archive.Handle, jobId);
        member.Text.Should().Contain(PlatformScope.DeploymentWideMessage);
        (await JobAsync(archive.Handle, jobId))!.State.Should().Be(TenantImportState.Queued, "a refused cancel changes nothing");

        foreach (var bad in new[] { "default", "Not_A_Handle" })
        {
            (await StartAsync(platform, bad, archive.File)).Status.Should().Be(HttpStatusCode.BadRequest, $"start for '{bad}'");
            (await GetAsync(platform, bad, jobId)).Status.Should().Be(HttpStatusCode.BadRequest, $"read for '{bad}'");
            (await DeleteAsync(platform, bad, jobId)).Status.Should().Be(HttpStatusCode.BadRequest, $"cancel for '{bad}'");
        }

        (await GetAsync(platform, archive.Handle, jobId)).Status.Should().Be(HttpStatusCode.OK);
        (await DeleteAsync(platform, archive.Handle, jobId)).Status.Should().Be(HttpStatusCode.OK);
        var next = NewArchive();
        (await StartAsync(platform, next.Handle, next.File)).Status.Should().Be(HttpStatusCode.Accepted);
    }

    // ---------------------------------------------------------------- audit, docs, contract

    [Fact]
    public async Task The_requested_and_cancelled_audit_rows_are_written_once()
    {
        var client = await PlatformAsync();
        var refusedArchive = NewArchive();
        var wrong = Track(NewHandle());
        (await StartAsync(client, wrong, refusedArchive.File)).Status.Should().Be(HttpStatusCode.Conflict);
        var (archive, jobId) = await StartedAsync(client);

        (await DeleteAsync(client, archive.Handle, jobId)).Status.Should().Be(HttpStatusCode.OK);
        (await DeleteAsync(client, archive.Handle, jobId)).Status.Should().Be(HttpStatusCode.Conflict);

        (await AuditAsync(wrong, TenantImportRunner.RequestedAction)).Should().Be(0, "a refused start is not requested");
        await using var session = Store.QuerySession();
        var rows = await session.Query<AuditEvent>()
            .Where(a => a.TargetType == TenantImportRunner.AuditTarget && a.TargetId == archive.Handle).ToListAsync(Ct);
        rows.Should().HaveCount(2);
        var requested = rows.Single(r => r.Action == TenantImportRunner.RequestedAction);
        var cancelled = rows.Single(r => r.Action == TenantImportRunner.CancelledAction);
        rows.Should().OnlyContain(r => r.TenantSlug == Tenant.DefaultSlug, "the platform's audit survives an erase of the handle");
        rows.Should().OnlyContain(r => r.ActorUserId != null);
        requested.Metadata.Should().ContainKeys("jobId", "file", "sources", "consistent", "enableWorkflows", "manifestSha256");
        requested.Metadata!["jobId"].ToString().Should().Be(jobId.ToString());
        cancelled.Metadata!["jobId"].ToString().Should().Be(jobId.ToString());
        JsonSerializer.Serialize(rows).Should().NotContain(_root);
    }

    [Fact]
    public void The_import_docs_tell_the_operator_to_copy_the_archive_before_the_erase()
    {
        var docs = File.ReadAllText(Path.Combine(RepoPaths.Root, "docs", "tenant-export-import.md"));

        docs.Should().Contain("Import an archive");
        docs.Should().Contain("Copy the archive into the import folder before you erase");
        docs.Should().Contain("POST /api/tenants/{handle}/imports");
        docs.Should().Contain("DELETE /api/tenants/{handle}/imports/{id}");
        docs.Should().Contain("tenant-import-jobs.sql", "the upgrade notes name the migration file");
    }

    [Fact]
    public async Task The_start_lists_202_404_and_409_and_the_other_routes_are_in_the_document()
    {
        using var doc = await OpenApiTagTests.FetchDocumentAsync(_fixture);
        var paths = doc.RootElement.GetProperty("paths");

        var start = paths.GetProperty("/api/tenants/{handle}/imports").GetProperty("post").GetProperty("responses");
        foreach (var code in new[] { "202", "400", "404", "409" })
        {
            start.TryGetProperty(code, out _).Should().BeTrue($"the start declares {code}");
        }

        start.TryGetProperty("200", out _).Should().BeFalse("the start answers 202 and never 200");

        var one = paths.GetProperty("/api/tenants/{handle}/imports/{id}");
        one.TryGetProperty("get", out _).Should().BeTrue();
        one.TryGetProperty("delete", out _).Should().BeTrue();
    }

    /// <summary>A file store that holds files and cannot erase them all, so the deployment cannot erase a tenant.</summary>
    private sealed class FilesThatCannotErase : IFileStore
    {
        public bool CanEraseAll => false;

        public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<StoredFileInfo?>(null);

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
    }

    private sealed class FakeWriter : ITenantImportWriter
    {
        public bool Available { get; set; } = true;

        public ValueTask<TenantImportLineResult> WriteAsync(TenantImportLine line, CancellationToken ct) =>
            throw new InvalidOperationException("No run is driven by these tests.");
    }
}
