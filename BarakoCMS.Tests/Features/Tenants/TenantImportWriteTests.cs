using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using BarakoCMS.Email.Smtp;
using BarakoCMS.Files.S3;
using barakoCMS.Features.Tenants;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Users;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Envelope;
using barakoCMS.Infrastructure.Links;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Numbering;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The row writer of a tenant import (#897). Each test makes a job from an archive and drives the runner with the real
/// <see cref="TenantImportRowWriter"/>, opened through the seam. The round trip uses the real
/// export of a seeded tenant. The hostile rows are lines of a hand built archive, and each ends the job with a fixed sentence,
/// with nothing of its chunk committed and no text of the line in the job, the audit or a log. Nothing waits on a clock.
/// </summary>
[Collection("IntegrationSerial")]
public class TenantImportWriteTests : IAsyncLifetime
{
    private const string Marker = "ARCHIVEMARKER";
    private static readonly string MailKey = TenantSettings.ValueKey("Email.Smtp", "From");
    private static readonly string UrlKey = TenantSettings.ValueKey("Files.S3", "PublicBaseUrl");

    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _handles = [];
    private readonly List<Guid> _users = [];
    private readonly List<Guid> _roles = [];
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"barako-import-write-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program>? _host;

    public TenantImportWriteTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ImportDir => Directory.CreateDirectory(Path.Combine(_root, "import")).FullName;

    private string ExportDir => Directory.CreateDirectory(Path.Combine(_root, "export")).FullName;

    private WebApplicationFactory<Program> Host => _host ??= BuildHost();

    private IDocumentStore Store => Host.Services.GetRequiredService<IDocumentStore>();

    private IConfiguration Config => Host.Services.GetRequiredService<IConfiguration>();

    private TenantDocumentWalker Walker => Host.Services.GetRequiredService<TenantDocumentWalker>();

    private TenantImportRunner Runner => Host.Services.GetRequiredService<TenantImportRunner>();

    private TenantImportService Service
    {
        get
        {
            var service = Host.Services.GetRequiredService<TenantImportService>();
            service.EnqueueRuns = false;
            return service;
        }
    }

    private TenantExportService Exports
    {
        get
        {
            var service = Host.Services.GetRequiredService<TenantExportService>();
            service.EnqueueRuns = false;
            return service;
        }
    }

    private WebApplicationFactory<Program> BuildHost()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Tenants:Import:Directory"] = ImportDir,
            ["Tenants:Export:Directory"] = ExportDir,
            ["Tenants:Export:BatchSize"] = "2",
            ["Tenants:Export:PartMaxRows"] = "3",
        };
        return _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(new CapturingSink(_logs));

                // The fixture host runs no modules and has an empty catalogue, so no settings key is declared and every value would be
                // dropped. This host knows the SMTP and S3 modules, as the settings tests' does.
                IBarakoModule[] modules = [new SmtpEmailModule(), new S3FilesModule()];
                services.RemoveAll<ModuleCatalogue>();
                services.AddSingleton(ModuleCatalogue.Of(modules, modules));

                // The seam: the row writer a build registers, opened. A production host registers it closed.
                services.RemoveAll<ITenantImportWriter>();
                services.AddSingleton<ITenantImportWriter>(sp =>
                    new TenantImportRowWriter(sp.GetRequiredService<IDocumentStore>(), TimeProvider.System, sp.GetRequiredService<ModuleCatalogue>()) { Available = true });
            });
        });
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
            foreach (var slug in _handles)
            {
                await using (var partition = Store.LightweightSession(slug))
                {
                    partition.DeleteWhere<TenantImportJob>(x => x.Id != Guid.Empty);
                    partition.DeleteWhere<TenantExportJob>(x => x.Id != Guid.Empty);
                    partition.DeleteWhere<barakoCMS.Models.JobRecord>(r => r.CommandType.Contains("TenantImportCommand"));
                    await partition.SaveChangesAsync();
                }

                await EraseIfThereAsync(eraser, slug);
                await using var shared = Store.LightweightSession();
                shared.DeleteWhere<Role>(r => r.TenantSlug == slug);
                shared.DeleteWhere<Tenant>(x => x.Slug == slug);
                shared.DeleteWhere<Membership>(x => x.TenantSlug == slug);
                shared.DeleteWhere<AuditEvent>(x => x.TargetId == slug || x.TenantSlug == slug);
                await shared.SaveChangesAsync();
            }

            await using var users = Store.LightweightSession();
            foreach (var id in _roles)
            {
                users.DeleteWhere<Role>(r => r.Id == id);
            }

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

    private async Task EraseIfThereAsync(TenantEraser eraser, string slug)
    {
        await using var shared = Store.LightweightSession();
        var tenant = await shared.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug);
        if (tenant is null || tenant.Status == TenantStatus.Erased)
        {
            return;
        }

        tenant.Status = TenantStatus.Suspended;
        shared.Store(tenant);
        await shared.SaveChangesAsync();
        for (var call = 0; call < 20; call++)
        {
            var outcome = await eraser.EraseAsync(slug, Guid.NewGuid(), "import-test", new TenantEraseLimits(50, 100_000), CancellationToken.None);
            if (outcome.Kind != TenantEraseKind.Partial)
            {
                break;
            }
        }
    }

    // ---------------------------------------------------------------- archives and jobs

    private sealed record Scenario(string Handle, string File, string Path, Guid JobId, Guid UserId);

    private static string NewHandle() => $"iw-{Guid.NewGuid():N}"[..16];

    private string Json(object document) => Store.Options.Serializer().ToJson(document);

    private string RoleLine(string handle, Guid? id = null, string? name = null) =>
        Json(new Role { Id = id ?? Guid.NewGuid(), Name = name ?? $"role-{Guid.NewGuid():N}", TenantSlug = handle });

    private string RedirectLine(string handle, Guid? id = null, string text = "") =>
        Json(new UrlRedirect { Id = id ?? Guid.NewGuid(), FromPath = $"/{handle}/{Guid.NewGuid():N}{text}", ToPath = "/to" });

    private static string CounterLine(string tenant, string series, string period, long value) =>
        JsonSerializer.Serialize(new Dictionary<string, object> { ["tenant_id"] = TenantScopes.TenantIdFor(tenant), ["series"] = series, ["period"] = period, ["last_value"] = value });

    private async Task<Guid> RequesterAsync()
    {
        var id = Guid.NewGuid();
        _users.Add(id);
        await using var session = Store.LightweightSession();
        session.Store(new User
        {
            Id = id, Username = $"iw-{id:n}"[..14], Email = $"iw-{id:n}@example.com", RoleIds = [SystemRoles.SuperAdminRoleId],
        });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    /// <summary>Builds the archive of a new handle, plans it and creates the job, the claim included. Nothing is run.</summary>
    private async Task<Scenario> NewAsync(
        Func<string, IEnumerable<ArchiveSource>> sources, string? tenantName = null, bool enableWorkflows = false,
        Func<string, byte[], byte[]>? tamper = null, Func<string, int, int>? declaredRows = null)
    {
        var handle = NewHandle();
        _handles.Add(handle);
        var file = $"{handle}.tenant-export.zip";
        var path = TenantImportTestArchive.Write(Walker.Inventory(), ImportDir, handle, sources(handle), file, tenantName, tamper, declaredRows);
        return await CreateJobAsync(handle, file, path, enableWorkflows);
    }

    private async Task<Scenario> CreateJobAsync(string handle, string file, string path, bool enableWorkflows)
    {
        var user = await RequesterAsync();
        TenantImportHandleState state;
        await using (var registry = Store.QuerySession())
        {
            state = await TenantImportAccess.StateOfAsync(registry, handle, Ct);
        }

        var planned = await TenantImportPlans.PlanAsync(path, handle, state, TenantExportOptions.From(Config), Walker, Ct);
        planned.Accepted.Should().BeTrue(string.Join("; ", planned.Plan.Refusals));
        var created = await Service.CreateAsync(handle, file, enableWorkflows, planned, user, "import-test", Ct);
        created.Kind.Should().Be(TenantImportCreateKind.Created);
        return new Scenario(handle, file, path, created.Job!.Id, user);
    }

    private async Task<TenantImportJob> JobAsync(Scenario s) => (await Service.FindAsync(s.Handle, s.JobId, Ct))!;

    /// <summary>The same job run to the end, one slice at a time, the way the queue would. Bounded.</summary>
    private async Task<TenantImportJob> RunToEndAsync(Scenario s)
    {
        for (var slice = 0; slice < 60; slice++)
        {
            if (!await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        return await JobAsync(s);
    }

    private T Make<T>() where T : class => ActivatorUtilities.CreateInstance<T>(Host.Services);

    private static string Fixed(string reason) => TenantImportMessages.Stopped(reason);

    private async Task<IReadOnlyList<Role>> RolesAsync(string handle)
    {
        await using var session = Store.QuerySession();
        return await session.Query<Role>().Where(r => r.TenantSlug == handle).ToListAsync(Ct);
    }

    private async Task<IReadOnlyList<UrlRedirect>> RedirectsAsync(string handle)
    {
        await using var session = Store.QuerySession(handle);
        return await session.Query<UrlRedirect>().ToListAsync(Ct);
    }

    private async Task<Tenant> TenantOfAsync(string handle)
    {
        await using var session = Store.QuerySession();
        return await session.Query<Tenant>().FirstAsync(t => t.Slug == handle, Ct);
    }

    private async Task<long?> CounterAsync(string handle, string series, string period)
    {
        await using var session = Store.QuerySession(handle);
        var found = await session.QueryAsync<long>(
            $"select last_value from {Store.Options.DatabaseSchemaName}.{NumberCounterTable.Name} where tenant_id = ? and series = ? and period = ?",
            Ct, TenantScopes.TenantIdFor(handle), series, period);
        return found.Count == 0 ? null : found[0];
    }

    private async Task SeedCounterAsync(string handle, string series, string period, long value)
    {
        await using var session = Store.LightweightSession(handle);
        session.QueueSqlCommand(
            $"insert into {Store.Options.DatabaseSchemaName}.{NumberCounterTable.Name} (tenant_id, series, period, last_value) values (?, ?, ?, ?)",
            TenantScopes.TenantIdFor(handle), series, period, value);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>What a failed job may show: nothing of the archive. The job, the audit rows of the handle and every log line are checked.</summary>
    private async Task AssertNoArchiveTextAsync(params Scenario[] scenarios)
    {
        foreach (var s in scenarios)
        {
            JsonSerializer.Serialize(await JobAsync(s)).Should().NotContain(Marker);
        }

        await using var session = Store.QuerySession();
        var handles = scenarios.Select(s => s.Handle).ToList();
        var audit = await session.Query<AuditEvent>().Where(a => handles.Contains(a.TargetId!) || handles.Contains(a.TenantSlug)).ToListAsync(Ct);
        audit.Should().NotBeEmpty();
        JsonSerializer.Serialize(audit).Should().NotContain(Marker);
        _logs.Should().NotBeEmpty();
        string.Join('\n', _logs).Should().NotContain(Marker);
    }

    // ---------------------------------------------------------------- a real export, an erase and an import

    /// <summary>Exports a seeded tenant, copies the archive to the import folder (the erase removes the export folder) and erases the handle.</summary>
    private async Task<(string Handle, string File, string Path)> ExportAndEraseAsync(string mark, int scale = 3, params Content[] more)
    {
        var handle = NewHandle();
        _handles.Add(handle);
        await TenantExportSeed.SeedAsync(Store, handle, scale, mark, TenantStatus.Suspended, secrets: true, Ct);
        await using (var extra = Store.LightweightSession(handle))
        {
            extra.Store(more);
            await extra.SaveChangesAsync(Ct);
        }

        var exported = await ExportAsync(handle);
        var file = $"{handle}.tenant-export.zip";
        var path = Path.Combine(ImportDir, file);
        File.Copy(exported, path, overwrite: true);

        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
        TenantEraseOutcome outcome;
        var calls = 0;
        do
        {
            outcome = await eraser.EraseAsync(handle, Guid.NewGuid(), "import-test", new TenantEraseLimits(50, 100_000), Ct);
        }
        while (outcome.Kind == TenantEraseKind.Partial && ++calls < 20);

        outcome.Kind.Should().Be(TenantEraseKind.Erased, outcome.Message);
        return (handle, file, path);
    }

    /// <summary>Runs an export of the handle to the end and copies the archive out of the export folder, to a path that is not erased with the handle.</summary>
    private async Task<string> ExportAsync(string handle)
    {
        var started = await Exports.StartAsync(handle, false, Guid.NewGuid(), "import-test", Ct);
        started.Kind.Should().Be(TenantExportKind.Ok, started.Message);
        for (var slice = 0; slice < 60; slice++)
        {
            if (!await Host.Services.GetRequiredService<TenantExportRunner>().RunAsync(handle, started.Job!.Id, TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        var job = (await Exports.FindAsync(handle, started.Job!.Id, Ct))!;
        job.State.Should().Be(TenantExportState.Completed, job.Message);
        await using var archive = Exports.OpenArchive(handle, job)!;
        var copy = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "copies")).FullName, $"{handle}-{Guid.NewGuid():N}.zip");
        await using (var target = File.Create(copy))
        {
            await archive.CopyToAsync(target, Ct);
        }

        return copy;
    }

    private static List<JsonNode> LinesOf(string zipPath, string sourceName)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var folder = $"data/{TenantExportPaths.SourceFolder(sourceName)}/part-";
        var lines = new List<JsonNode>();
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith(folder, StringComparison.Ordinal)).OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            using var reader = new StreamReader(entry.Open());
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                lines.Add(JsonNode.Parse(line)!);
            }
        }

        return lines;
    }

    /// <summary>
    /// The lines of a source as the round trip compares them. Named exceptions, each with its reason: the stamp of a workflow run, which
    /// <c>WorkflowRunStampListener</c> sets on every save; the arming time and the imported mark of a workflow, which an import sets; the
    /// <c>Redacted</c> mark of a workflow execution log, which the writer sets; and the tenant row, of which an import takes the name and the branding only.
    /// </summary>
    private static JsonNode Comparable(string sourceName, JsonNode line)
    {
        var copy = JsonNode.Parse(line.ToJsonString())!;
        if (copy is not JsonObject o)
        {
            return copy;
        }

        if (sourceName == typeof(WorkflowRun).FullName)
        {
            o.Remove("UpdatedAt");
            o.Remove("Imported");
        }

        if (sourceName == typeof(WorkflowDefinition).FullName)
        {
            o.Remove("ScheduleArmedAt");

            // The import marks a definition nobody has saved here, and the source's is not marked.
            o.Remove("Imported");
        }

        // The export writes a log as it is stored, and the writer marks every log it writes redacted (it applies the stored
        // redaction as the row goes in), so a log that was not marked in the source is marked in the second export.
        if (sourceName == typeof(WorkflowExecutionLog).FullName)
        {
            o.Remove("Redacted");
        }

        if (sourceName == typeof(Tenant).FullName)
        {
            return new JsonObject { ["Name"] = o["Name"]?.DeepClone(), ["Branding"] = o["Branding"]?.DeepClone() };
        }

        return copy;
    }

    [Fact]
    public async Task Export_erase_import_export_gives_equal_parts_for_every_imported_source()
    {
        var (handle, file, path) = await ExportAndEraseAsync("roundtrip-mark");
        var first = path;
        var s = await CreateJobAsync(handle, file, path, enableWorkflows: true);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        job.Warnings.Should().BeEmpty("a seeded tenant has a clean name and no branding");
        var second = await ExportAsync(handle);
        var compared = new List<string>();
        foreach (var progress in job.Sources.Where(p => p.Total > 0))
        {
            var before = LinesOf(first, progress.Name);
            var after = LinesOf(second, progress.Name);

            before.Should().NotBeEmpty(progress.Name);
            after.Should().HaveCount(before.Count, progress.Name);
            for (var i = 0; i < before.Count; i++)
            {
                JsonNode.DeepEquals(Comparable(progress.Name, before[i]), Comparable(progress.Name, after[i]))
                    .Should().BeTrue($"{progress.Name} row {i}: {before[i].ToJsonString()} against {after[i].ToJsonString()}");
            }

            compared.Add(progress.Name);
        }

        compared.Should().Contain([
            typeof(Content).FullName!, typeof(UrlRedirect).FullName!, typeof(Role).FullName!, typeof(TenantSettings).FullName!,
            typeof(EmailSettings).FullName!, typeof(CdnPurgeSettings).FullName!, typeof(WorkflowDefinition).FullName!,
            typeof(WorkflowRun).FullName!, typeof(Tenant).FullName!, NumberCounterTable.Name,
        ]);

        // The history is there for the second export to meet: every entry has a stream whose fold is its row, started by the import.
        await using var read = Store.QuerySession(handle);
        var entries = await read.Query<Content>().ToListAsync(Ct);
        entries.Should().NotBeEmpty();
        foreach (var entry in entries)
        {
            var stream = await read.Events.FetchStreamAsync(entry.Id, token: Ct);
            stream.Should().NotBeEmpty();
            stream.Should().OnlyContain(e => e.GetHeader(ImportedEvents.Header) != null);
            var folded = barakoCMS.Infrastructure.Services.ContentProjection.Fold(stream)!;
            (folded.ContentType, folded.Status, folded.CreatedAt, folded.UpdatedAt, folded.CreatedBy, folded.LastModifiedBy)
                .Should().Be((entry.ContentType, entry.Status, entry.CreatedAt, entry.UpdatedAt, entry.CreatedBy, entry.LastModifiedBy));
        }
    }

    [Fact]
    public async Task An_erase_drops_the_stored_list_totals_and_an_import_counts_them_again()
    {
        Content Published(SensitivityLevel sensitivity) => new()
        {
            Id = Guid.NewGuid(), ContentType = "export_0", Status = ContentStatus.Published, Sensitivity = sensitivity,
            Data = new() { ["v"] = "totals-mark" },
        };
        var (handle, file, path) = await ExportAndEraseAsync(
            "totals-mark", 3, Published(SensitivityLevel.Public), Published(SensitivityLevel.Members));
        var schema = Store.Options.DatabaseSchemaName;
        async Task<int> CountAsync(string sql)
        {
            await using var session = Store.QuerySession();
            return (await session.QueryAsync<int>(sql, Ct, handle)).Single();
        }

        var rows = $"select count(*)::int from {schema}.barako_list_counts where tenant_id = ?";
        var stored = $"select coalesce(sum(n), 0)::int from {schema}.barako_list_counts where tenant_id = ?";
        (await CountAsync(rows)).Should().Be(0, "an erase leaves no row that names the tenant");

        var job = await RunToEndAsync(await CreateJobAsync(handle, file, path, enableWorkflows: false));

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        (await CountAsync(stored)).Should().Be(2, "the imported drafts are not counted");
    }

    [Fact]
    public async Task The_sources_the_host_skips_are_absent_after_an_import_and_listed_on_the_job()
    {
        var (handle, file, path) = await ExportAndEraseAsync("skipped-mark");
        var s = await CreateJobAsync(handle, file, path, enableWorkflows: false);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        job.WillSkip.Should().NotBeEmpty();
        job.WillSkip.Select(w => w.Source).Should().Contain([CoreTenantImportPolicies.StoredFileSource, typeof(ApiKey).FullName!, typeof(TenantDomain).FullName!, typeof(Station).FullName!]);
        job.Sources.Select(p => p.Name).Should().NotContain([CoreTenantImportPolicies.StoredFileSource, typeof(ApiKey).FullName!, typeof(AuditEvent).FullName!]);
        await using var shared = Store.QuerySession();
        (await shared.Query<ApiKey>().CountAsync(k => k.TenantSlug == handle, Ct)).Should().Be(0, "an import mints no key");
        (await shared.Query<TenantDomain>().CountAsync(d => d.TenantSlug == handle, Ct)).Should().Be(0);
        (await shared.Query<AuditEvent>().CountAsync(a => a.TenantSlug == handle && a.Action == "export.seeded", Ct)).Should().Be(0, "the audit log is not replayed");
        await using var partition = Store.QuerySession(handle);
        (await partition.Query<BarakoCMS.Files.StoredFile>().CountAsync(Ct)).Should().Be(0, "a record of a file with no bytes would point at nothing");
    }

    [Fact]
    public async Task A_job_lists_its_sources_in_the_order_the_import_writes_them_and_no_chunk_holds_two_sources()
    {
        var (handle, file, path) = await ExportAndEraseAsync("order-mark");
        var s = await CreateJobAsync(handle, file, path, enableWorkflows: false);

        var created = await JobAsync(s);
        var names = created.Sources.Select(p => p.Name).ToList();

        names.Should().NotBeEmpty();
        names.Should().Equal(TenantImportOrder.Sort(names));
        names[0].Should().Be(typeof(ContentTypeDefinition).FullName);
        names.TakeLast(4).Should().Equal(
            [typeof(EmailSettings).FullName!, typeof(CdnPurgeSettings).FullName!, typeof(Tenant).FullName!, NumberCounterTable.Name],
            "the counters are last, the tenant row before them, and mail and the purge settings late");
        names.IndexOf(typeof(CdnPurgeSettings).FullName!).Should().BeGreaterThan(names.IndexOf(typeof(Content).FullName!), "nothing a purge could follow is written after it");

        // Each chunk writes rows of one source, so the commit that makes CdnPurgeSettings exist writes nothing else.
        var previous = created.Sources.ToDictionary(p => p.Name, p => p.Done);
        var changed = new List<int>();
        Runner.AfterChunk = async _ =>
        {
            var now = (await JobAsync(s)).Sources.ToDictionary(p => p.Name, p => p.Done);
            changed.Add(now.Count(kv => kv.Value != previous[kv.Key]));
            previous = now;
        };
        try
        {
            var job = await RunToEndAsync(s);

            job.State.Should().Be(TenantImportState.Completed, job.Message);
        }
        finally
        {
            Runner.AfterChunk = null;
        }

        changed.Should().NotBeEmpty();
        changed.Should().OnlyContain(n => n <= 1);
    }

    // ---------------------------------------------------------------- what each source's rule does

    private WorkflowRun RunWith(RunStatus status, DateTimeOffset? updatedAt = null) => new()
    {
        Id = Guid.NewGuid(), Status = status, WorkflowDefinitionId = Guid.NewGuid(), WorkflowName = "flow", ContentType = "page", TriggerEvent = "Created",
        UpdatedAt = updatedAt ?? DateTimeOffset.UtcNow,
    };

    private static FieldChange ChangeWith(FieldChangeState state) =>
        new() { Id = Guid.NewGuid(), ContentType = "page", Field = "title", Kind = FieldChangeKind.Rename, NewName = "headline", State = state };

    [Fact]
    public async Task A_row_of_running_work_is_left_out_and_counted_and_a_finished_one_is_written()
    {
        var s = await NewAsync(h => [
            ArchiveSource.Of(typeof(WorkflowRun), [.. new[]
            {
                RunStatus.Pending, RunStatus.Running, RunStatus.Succeeded, RunStatus.Failed, RunStatus.PartiallyFailed, RunStatus.Cancelled, RunStatus.Parked,
            }.Select(st => Json(RunWith(st)))]),
            ArchiveSource.Of(typeof(FieldChange), [.. Enum.GetValues<FieldChangeState>().Select(st => Json(ChangeWith(st)))]),
            ArchiveSource.Of(typeof(BarakoCMS.Import.ImportJob), [
                Json(new BarakoCMS.Import.ImportJob { Id = Guid.NewGuid(), State = BarakoCMS.Import.ImportJobState.Running }),
                Json(new BarakoCMS.Import.ImportJob { Id = Guid.NewGuid(), State = BarakoCMS.Import.ImportJobState.Completed })]),
        ]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        var runs = job.Sources.Single(p => p.Name == typeof(WorkflowRun).FullName);
        runs.Total.Should().Be(7);
        runs.SkippedRunning.Should().Be(3, "Pending, Running and Parked are not over");
        var changes = job.Sources.Single(p => p.Name == typeof(FieldChange).FullName);
        changes.SkippedRunning.Should().Be(1, "only Running is not over");
        job.Sources.Single(p => p.Name == CoreTenantImportPolicies.ImportJobSource).SkippedRunning.Should().Be(1);

        await using var session = Store.QuerySession(s.Handle);
        var written = await session.Query<WorkflowRun>().ToListAsync(Ct);
        written.Should().HaveCount(4);
        written.Select(r => r.Status).Should().BeEquivalentTo([RunStatus.Succeeded, RunStatus.Failed, RunStatus.PartiallyFailed, RunStatus.Cancelled]);
        (await session.Query<FieldChange>().ToListAsync(Ct)).Select(c => c.State).Should().NotContain(FieldChangeState.Running).And.HaveCount(3);
        (await session.Query<BarakoCMS.Import.ImportJob>().ToListAsync(Ct)).Should().ContainSingle().Which.State.Should().Be(BarakoCMS.Import.ImportJobState.Completed);
    }

    [Fact]
    public async Task A_finished_run_is_written_with_no_user_to_act_as_and_marked_imported()
    {
        var source = Guid.NewGuid();
        WorkflowRun Run(RunStatus status)
        {
            var run = RunWith(status);
            run.RunAsUserId = source;
            run.RunAsContentTypes = ["page"];
            return run;
        }

        var s = await NewAsync(h => [ArchiveSource.Of(typeof(WorkflowRun), [
            Json(Run(RunStatus.Failed)), Json(Run(RunStatus.PartiallyFailed)), Json(Run(RunStatus.Succeeded))])], enableWorkflows: true);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        await using var session = Store.QuerySession(s.Handle);
        var runs = await session.Query<WorkflowRun>().ToListAsync(Ct);
        runs.Should().HaveCount(3);
        runs.Should().OnlyContain(r => r.RunAsUserId == null, "the runner builds the identity of every attempt, a retry included, from RunAsUserId");
        runs.Should().OnlyContain(r => r.RunAsContentTypes == null);
        runs.Should().OnlyContain(r => r.Imported, "a run with no user reads as nobody and judges no rights, so the runner and the retry route refuse an imported run");
    }

    [Fact]
    public async Task An_imported_workflow_run_is_restamped_by_the_listener_which_is_the_one_named_difference_of_the_round_trip()
    {
        var archivedAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var s = await NewAsync(h => [ArchiveSource.Of(typeof(WorkflowRun), [Json(RunWith(RunStatus.Succeeded, archivedAt))])]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        await using var session = Store.QuerySession(s.Handle);
        (await session.Query<WorkflowRun>().ToListAsync(Ct)).Should().ContainSingle().Which.UpdatedAt.Should().BeAfter(archivedAt.AddYears(5));
    }

    [Fact]
    public async Task A_workflow_and_a_sync_are_written_disabled_with_the_schedule_armed_at_the_write_and_kept_with_enableWorkflows()
    {
        var armedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var before = DateTime.UtcNow.AddSeconds(-1);
        ArchiveSource[] Sources(string h) =>
        [
            ArchiveSource.Of(typeof(WorkflowDefinition), [
                Json(new WorkflowDefinition { Id = Guid.NewGuid(), Name = "on", TriggerContentType = "page", TriggerEvent = "Created", Enabled = true, ScheduleArmedAt = armedAt }),
                Json(new WorkflowDefinition { Id = Guid.NewGuid(), Name = "off", TriggerContentType = "page", TriggerEvent = "Created", Enabled = false, ScheduleArmedAt = armedAt })]),
            ArchiveSource.Of(typeof(CollectionSync), [
                Json(new CollectionSync { Id = Guid.NewGuid(), Name = "sync", Slug = $"sync-{h}", ContentType = "page", Enabled = true })]),
        ];
        var closed = await NewAsync(Sources, enableWorkflows: false);
        var open = await NewAsync(Sources, enableWorkflows: true);

        (await RunToEndAsync(closed)).State.Should().Be(TenantImportState.Completed);
        (await RunToEndAsync(open)).State.Should().Be(TenantImportState.Completed);

        await using (var session = Store.QuerySession(closed.Handle))
        {
            var workflows = await session.Query<WorkflowDefinition>().ToListAsync(Ct);
            workflows.Should().HaveCount(2);
            workflows.Should().OnlyContain(w => !w.Enabled);
            workflows.Should().OnlyContain(w => w.ScheduleArmedAt >= before);
            (await session.Query<CollectionSync>().ToListAsync(Ct)).Should().ContainSingle().Which.Enabled.Should().BeFalse();
        }

        await using (var session = Store.QuerySession(open.Handle))
        {
            var workflows = await session.Query<WorkflowDefinition>().ToListAsync(Ct);
            workflows.Single(w => w.Name == "on").Enabled.Should().BeTrue();
            workflows.Single(w => w.Name == "off").Enabled.Should().BeFalse();
            workflows.Should().OnlyContain(w => w.ScheduleArmedAt >= before, "the schedule counts its due times from the import even when workflows are kept");
            (await session.Query<CollectionSync>().ToListAsync(Ct)).Should().ContainSingle().Which.Enabled.Should().BeTrue();
        }
    }

#pragma warning disable CS0618 // Branding is obsolete, and an import still carries it
    [Fact]
    public async Task A_hostile_name_and_branding_in_the_tenant_row_are_cleaned_cut_and_validated_like_a_put()
    {
        var other = Guid.NewGuid();
        var hostileBranding = Enumerable.Range(0, 30).ToDictionary(i => $"key{i:D2}", i => $"v\u0007{i}");
        hostileBranding[" "] = "blank";
        var s = await NewAsync(h => [ArchiveSource.Of(typeof(Tenant), [Json(new Tenant
        {
            Id = Guid.NewGuid(), Slug = h, Name = $"  {Marker}\u0007​ name {new string('y', 400)}", Branding = hostileBranding,
            Domains = ["evil.example.com"], Status = TenantStatus.Suspended, AccountId = other,
        })])], tenantName: "claimed name");
        var blank = await NewAsync(h => [ArchiveSource.Of(typeof(Tenant), [Json(new Tenant { Id = Guid.NewGuid(), Slug = h, Name = " \u0007​ ", Branding = [] })])], tenantName: "claimed name");

        var job = await RunToEndAsync(s);
        var blankJob = await RunToEndAsync(blank);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        var tenant = await TenantOfAsync(s.Handle);
        tenant.Name.Should().StartWith($"{Marker} name yyy").And.NotContain("\u0007").And.NotContain("​");
        tenant.Name.Length.Should().BeLessThanOrEqualTo(TenantImportLimits.MaxText);
        tenant.Branding.Should().HaveCount(TenantImportLimits.MaxBrandingEntries);
        tenant.Branding.Values.Should().OnlyContain(v => !v.Contains('\u0007'));
        job.Warnings[TenantImportTenantRow.BrandingDropped].Should().Be(31 - TenantImportLimits.MaxBrandingEntries);
        job.Warnings.Should().NotContainKey(TenantImportTenantRow.NameDropped);
        tenant.Domains.Should().BeEmpty("hostnames belong to DNS and are not taken from a file");
        tenant.AccountId.Should().BeNull("only the name and the branding of the row are used");
        tenant.Status.Should().Be(TenantStatus.Active, "the import activates it, whatever the row said");

        blankJob.State.Should().Be(TenantImportState.Completed, blankJob.Message);
        (await TenantOfAsync(blank.Handle)).Name.Should().Be("claimed name");
        blankJob.Warnings[TenantImportTenantRow.NameDropped].Should().Be(1);
    }
#pragma warning restore CS0618

    // ---------------------------------------------------------------- hostile rows

    [Fact]
    public async Task A_settings_row_with_another_handles_derived_id_and_a_role_with_no_tenant_slug_fail_the_job_and_commit_nothing()
    {
        var elsewhere = NewHandle();
        _handles.Add(elsewhere);
        var scenarios = new List<(Scenario Scenario, Func<Task> NothingPlanted)>();

        async Task<Scenario> Fail(Func<string, ArchiveSource> source)
        {
            var s = await NewAsync(h => [source(h)]);
            var job = await RunToEndAsync(s);

            job.State.Should().Be(TenantImportState.Failed);
            job.Message.Should().Be(Fixed(TenantImportMessages.OtherTenantRow));
            job.Sources.Should().OnlyContain(p => p.Done == 0, "the chunk with the row committed nothing");
            return s;
        }

        await Fail(h => ArchiveSource.Of(typeof(TenantSettings), [Json(new TenantSettings { Id = TenantSettings.IdForTenant(elsewhere), TenantSlug = h })]));
        await Fail(h => ArchiveSource.Of(typeof(EmailSettings), [Json(new EmailSettings { Id = EmailSettings.IdForTenant(elsewhere), TenantSlug = h })]));
        await Fail(h => ArchiveSource.Of(typeof(CdnPurgeSettings), [Json(new CdnPurgeSettings { Id = CdnPurgeSettings.IdForTenant(elsewhere), TenantSlug = h })]));
        var platformRole = await Fail(h => ArchiveSource.Of(typeof(Role), [Json(new Role { Id = Guid.NewGuid(), Name = "platform", TenantSlug = null })]));

        await using var session = Store.QuerySession();
        (await session.LoadAsync<TenantSettings>(TenantSettings.IdForTenant(elsewhere), Ct)).Should().BeNull("nothing was planted for the other handle");
        (await session.LoadAsync<EmailSettings>(EmailSettings.IdForTenant(elsewhere), Ct)).Should().BeNull();
        (await session.LoadAsync<CdnPurgeSettings>(CdnPurgeSettings.IdForTenant(elsewhere), Ct)).Should().BeNull();
        (await session.Query<Role>().CountAsync(r => r.TenantSlug == null && r.Name == "platform", Ct)).Should().Be(0);
        scenarios.Should().BeEmpty();
        platformRole.Handle.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_row_that_names_another_handle_ends_the_job_with_a_fixed_sentence_and_nothing_of_its_chunk_committed()
    {
        var elsewhere = NewHandle();
        var roles = await NewAsync(h => [ArchiveSource.Of(typeof(Role), [
            RoleLine(h), RoleLine(h), RoleLine(h), Json(new Role { Id = Guid.NewGuid(), Name = Marker, TenantSlug = elsewhere }), RoleLine(h)])]);
        var tenant = await NewAsync(h => [ArchiveSource.Of(typeof(Tenant), [Json(new Tenant { Id = Guid.NewGuid(), Slug = elsewhere, Name = Marker })])], tenantName: "claimed name");

        var job = await RunToEndAsync(roles);
        var tenantJob = await RunToEndAsync(tenant);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.OtherTenantRow));
        job.Sources.Single().Done.Should().Be(2, "the first chunk of two rows committed, and the one with the bad row did not");
        (await RolesAsync(roles.Handle)).Should().HaveCount(2);
        (await RolesAsync(elsewhere)).Should().BeEmpty();
        tenantJob.State.Should().Be(TenantImportState.Failed);
        tenantJob.Message.Should().Be(Fixed(TenantImportMessages.OtherTenantRow));
        (await TenantOfAsync(tenant.Handle)).Name.Should().Be("claimed name");
        (await TenantOfAsync(tenant.Handle)).Status.Should().Be(TenantStatus.Suspended, "a failed import leaves the handle suspended");
        await AssertNoArchiveTextAsync(roles, tenant);
    }

    [Fact]
    public async Task A_counter_with_another_tenant_id_ends_the_job_and_writes_no_counter()
    {
        var elsewhere = NewHandle();
        var s = await NewAsync(h => [ArchiveSource.Table(NumberCounterTable.Name, [CounterLine(h, "own", "all", 4), CounterLine(elsewhere, $"{Marker}-series", "all", 9)])]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.OtherTenantRow));
        (await CounterAsync(s.Handle, "own", "all")).Should().BeNull("the chunk holds both lines and neither committed");
        (await CounterAsync(elsewhere, $"{Marker}-series", "all")).Should().BeNull();
        await AssertNoArchiveTextAsync(s);
    }

    [Fact]
    public async Task A_counter_that_is_not_a_valid_counter_ends_the_job_with_a_fixed_sentence()
    {
        var bad = new Dictionary<string, Func<string, string>>
        {
            ["empty series"] = h => CounterLine(h, "", "all", 1),
            ["series over the limit"] = h => CounterLine(h, new string('s', TenantImportLimits.MaxCounterText + 1), "all", 1),
            ["period over the limit"] = h => CounterLine(h, "series", new string('p', TenantImportLimits.MaxCounterText + 1), 1),
            ["control character"] = h => CounterLine(h, "se\u0001ries", "all", 1),
            ["negative value"] = h => CounterLine(h, "series", "all", -1),
            ["fractional value"] = h => $"{{\"tenant_id\":\"{TenantScopes.TenantIdFor(h)}\",\"series\":\"series\",\"period\":\"all\",\"last_value\":1.5}}",
            ["text value"] = h => $"{{\"tenant_id\":\"{TenantScopes.TenantIdFor(h)}\",\"series\":\"series\",\"period\":\"all\",\"last_value\":\"1\"}}",
            ["extra column"] = h => $"{{\"tenant_id\":\"{TenantScopes.TenantIdFor(h)}\",\"series\":\"series\",\"period\":\"all\",\"last_value\":1,\"{Marker}\":1}}",
            ["missing column"] = h => $"{{\"tenant_id\":\"{TenantScopes.TenantIdFor(h)}\",\"series\":\"series\",\"last_value\":1}}",
            ["not an object"] = _ => "[1]",
            ["value the allocators cannot add one to"] = h => CounterLine(h, "series", "all", long.MaxValue),
        };
        bad.Should().NotBeEmpty();

        foreach (var (what, line) in bad)
        {
            var s = await NewAsync(h => [ArchiveSource.Table(NumberCounterTable.Name, [line(h)])]);

            var job = await RunToEndAsync(s);

            job.State.Should().Be(TenantImportState.Failed, what);
            job.Message.Should().Be(Fixed(TenantImportMessages.BadCounter), what);
            (await CounterAsync(s.Handle, "series", "all")).Should().BeNull(what);
        }

        var edge = await NewAsync(h => [ArchiveSource.Table(NumberCounterTable.Name, [
            CounterLine(h, new string('s', TenantImportLimits.MaxCounterText), new string('p', TenantImportLimits.MaxCounterText), long.MaxValue - 1), CounterLine(h, "zero", "all", 0)])]);
        (await RunToEndAsync(edge)).State.Should().Be(TenantImportState.Completed, "a series and period at the limit, the largest value an allocator can add one to and zero are valid");
        (await CounterAsync(edge.Handle, "zero", "all")).Should().Be(0);
    }

    [Fact]
    public async Task A_second_import_into_a_handle_that_already_allocated_keeps_the_higher_counter_value()
    {
        var s = await NewAsync(h => [ArchiveSource.Table(NumberCounterTable.Name, [
            CounterLine(h, "keep", "all", 5), CounterLine(h, "raise", "all", 9), CounterLine(h, "fresh", "2026", 7), CounterLine(h, "keep", "all", 3)])]);
        await SeedCounterAsync(s.Handle, "keep", "all", 10);
        await SeedCounterAsync(s.Handle, "raise", "all", 1);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        (await CounterAsync(s.Handle, "keep", "all")).Should().Be(10, "the higher value is the one the handle already had");
        (await CounterAsync(s.Handle, "raise", "all")).Should().Be(9);
        (await CounterAsync(s.Handle, "fresh", "2026")).Should().Be(7);
    }

    [Fact]
    public async Task A_row_whose_id_exists_in_a_shared_table_fails_the_job_and_never_overwrites_the_existing_row()
    {
        var elsewhere = NewHandle();
        _handles.Add(elsewhere);
        var id = Guid.NewGuid();
        await using (var shared = Store.LightweightSession())
        {
            shared.Store(new Role { Id = id, Name = "theirs", TenantSlug = elsewhere });
            await shared.SaveChangesAsync(Ct);
        }

        var s = await NewAsync(h => [ArchiveSource.Of(typeof(Role), [RoleLine(h, id, Marker)])]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.DuplicateRow));
        var theirs = (await RolesAsync(elsewhere)).Should().ContainSingle().Which;
        theirs.Name.Should().Be("theirs");
        theirs.TenantSlug.Should().Be(elsewhere);
        (await RolesAsync(s.Handle)).Should().BeEmpty();
        await AssertNoArchiveTextAsync(s);
    }

    [Fact]
    public async Task A_row_whose_id_exists_in_another_tenant_of_a_conjoined_table_is_written_and_a_repeated_id_fails()
    {
        var elsewhere = NewHandle();
        _handles.Add(elsewhere);
        var shared = Guid.NewGuid();
        await using (var theirs = Store.LightweightSession(elsewhere))
        {
            theirs.Store(new UrlRedirect { Id = shared, FromPath = "/theirs", ToPath = "/to" });
            await theirs.SaveChangesAsync(Ct);
        }

        var repeated = Guid.NewGuid();
        var same = await NewAsync(h => [ArchiveSource.Of(typeof(UrlRedirect), [RedirectLine(h, shared)])]);
        var twice = await NewAsync(h => [ArchiveSource.Of(typeof(UrlRedirect), [
            RedirectLine(h, repeated), RedirectLine(h), RedirectLine(h, repeated, Marker), RedirectLine(h)])]);

        var sameJob = await RunToEndAsync(same);
        var twiceJob = await RunToEndAsync(twice);

        sameJob.State.Should().Be(TenantImportState.Completed, sameJob.Message);
        (await RedirectsAsync(same.Handle)).Should().ContainSingle().Which.Id.Should().Be(shared);
        (await RedirectsAsync(elsewhere)).Should().ContainSingle().Which.FromPath.Should().Be("/theirs", "the other tenant's row is its own");
        twiceJob.State.Should().Be(TenantImportState.Failed);
        twiceJob.Message.Should().Be(Fixed(TenantImportMessages.DuplicateRow));
        twiceJob.Sources.Single().Done.Should().Be(2);
        (await RedirectsAsync(twice.Handle)).Should().HaveCount(2, "the chunk with the repeated id committed nothing");
        await AssertNoArchiveTextAsync(twice);
    }

    [Fact]
    public async Task A_line_that_is_not_a_row_of_its_source_ends_the_job_with_a_fixed_sentence_and_leaves_no_text_of_it()
    {
        var empty = Guid.Empty.ToString();
        var cases = new Dictionary<string, (string Line, string Sentence)>
        {
            ["type marker"] = ($"{{\"$type\":\"System.IO.File, {Marker}\",\"Id\":\"{Guid.NewGuid()}\",\"FromPath\":\"/a\",\"ToPath\":\"/b\"}}", TenantImportMessages.BadRow),
            ["array"] = ($"[\"{Marker}\"]", TenantImportMessages.BadRow),
            ["text"] = ($"{Marker} is not json", TenantImportMessages.BadRow),
            ["a value of the wrong type"] = ($"{{\"Id\":\"{Guid.NewGuid()}\",\"FromPath\":{{\"{Marker}\":1}},\"ToPath\":\"/b\"}}", TenantImportMessages.BadRow),
            ["nested too deep"] = ($"{{\"Id\":\"{Guid.NewGuid()}\",\"{Marker}\":{new string('[', TenantImportLimits.MaxRowDepth + 1)}{new string(']', TenantImportLimits.MaxRowDepth + 1)}}}", TenantImportMessages.BadRow),
            ["no id"] = ($"{{\"FromPath\":\"/{Marker}\",\"ToPath\":\"/b\"}}", TenantImportMessages.BadRowId),
            ["an empty id"] = ($"{{\"Id\":\"{empty}\",\"FromPath\":\"/{Marker}\",\"ToPath\":\"/b\"}}", TenantImportMessages.BadRowId),
            ["a value the database refuses"] = (Json(new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{Marker}\0", ToPath = "/b" }), TenantImportMessages.BadRow),
        };
        var scenarios = new List<Scenario>();

        foreach (var (what, (line, sentence)) in cases)
        {
            var s = await NewAsync(h => [ArchiveSource.Of(typeof(UrlRedirect), [RedirectLine(h), line])]);
            scenarios.Add(s);

            var job = await RunToEndAsync(s);

            job.State.Should().Be(TenantImportState.Failed, what);
            job.Message.Should().Be(Fixed(sentence), what);
            (await RedirectsAsync(s.Handle)).Should().BeEmpty($"{what}: the good line shares its chunk with the bad one");
        }

        await AssertNoArchiveTextAsync([.. scenarios]);
    }

    [Fact]
    public async Task A_part_with_more_rows_than_its_count_and_a_changed_byte_fail_before_any_row_is_written()
    {
        // The rows of the source still add up (2 + 4), so the plan accepts the manifest. Only reading the parts shows it.
        var more = await NewAsync(
            h => [ArchiveSource.Of(typeof(UrlRedirect), [RedirectLine(h), RedirectLine(h), RedirectLine(h)], [RedirectLine(h), RedirectLine(h), RedirectLine(h)])],
            declaredRows: (path, rows) => path.EndsWith("part-0001.ndjson", StringComparison.Ordinal) ? 2 : path.EndsWith("part-0002.ndjson", StringComparison.Ordinal) ? 4 : rows);

        // The same manifest and the same lengths, one byte of the second part changed after the job was made: only the hash tells.
        var lines = new List<List<string>>();
        var changed = await NewAsync(h =>
        {
            lines.Add([RedirectLine(h), RedirectLine(h), RedirectLine(h)]);
            lines.Add([RedirectLine(h), RedirectLine(h), RedirectLine(h)]);
            return [ArchiveSource.Of(typeof(UrlRedirect), lines[0], lines[1])];
        });
        TenantImportTestArchive.Write(
            Walker.Inventory(), ImportDir, changed.Handle, [ArchiveSource.Of(typeof(UrlRedirect), lines[0], lines[1])], changed.File,
            tamper: (path, data) => { var copy = (byte[])data.Clone(); if (path.EndsWith("part-0002.ndjson", StringComparison.Ordinal)) { copy[^2] = (byte)'?'; } return copy; });
        await using (var session = Store.LightweightSession(changed.Handle))
        {
            var job = (await session.LoadAsync<TenantImportJob>(changed.JobId, Ct))!;
            job.ArchiveBytes = new FileInfo(changed.Path).Length;
            session.Store(job);
            await session.SaveChangesAsync(Ct);
        }

        var moreJob = await RunToEndAsync(more);
        var changedJob = await RunToEndAsync(changed);

        foreach (var (s, job) in new[] { (more, moreJob), (changed, changedJob) })
        {
            job.State.Should().Be(TenantImportState.Failed);
            job.Message.Should().Be(Fixed(TenantImportMessages.Changed));
            job.Phase.Should().Be(TenantImportPhase.Verify, "a damaged archive is found before the first row is written");
            job.Sources.Sum(p => p.Done).Should().Be(0);
            (await RedirectsAsync(s.Handle)).Should().BeEmpty();
        }
    }

    // ---------------------------------------------------------------- what an import never grants

    private async Task<Guid> PlatformRoleAsync(string name, params string[] capabilities)
    {
        var id = Guid.NewGuid();
        _roles.Add(id);
        await using var session = Store.LightweightSession();
        session.Store(new Role { Id = id, Name = name, TenantSlug = null, IsPlatform = true, SystemCapabilities = [.. capabilities] });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    [Fact]
    public async Task A_role_that_reaches_past_its_handle_ends_the_job_with_a_fixed_sentence_and_commits_nothing()
    {
        var cases = new Dictionary<string, Func<string, Role>>
        {
            ["flagged platform"] = h => new Role { Id = Guid.NewGuid(), Name = $"p-{Guid.NewGuid():N}", TenantSlug = h, IsPlatform = true },
            ["a built in id"] = h => new Role { Id = SystemRoles.UserRoleId, Name = $"p-{Guid.NewGuid():N}", TenantSlug = h },
            ["the SuperAdmin id"] = h => new Role { Id = SystemRoles.SuperAdminRoleId, Name = $"p-{Guid.NewGuid():N}", TenantSlug = h },
            ["a reserved name"] = h => new Role { Id = Guid.NewGuid(), Name = "SuperAdmin", TenantSlug = h },
            ["a platform capability"] = h => new Role { Id = Guid.NewGuid(), Name = $"p-{Guid.NewGuid():N}", TenantSlug = h, SystemCapabilities = [SystemCapabilities.ManageRoles] },
            ["the wildcard capability"] = h => new Role { Id = Guid.NewGuid(), Name = $"p-{Guid.NewGuid():N}", TenantSlug = h, SystemCapabilities = ["*"] },
            ["the wildcard capability with padding"] = h => new Role { Id = Guid.NewGuid(), Name = $"p-{Guid.NewGuid():N}", TenantSlug = h, SystemCapabilities = [" * "] },
        };
        var scenarios = new List<Scenario>();

        foreach (var (what, role) in cases)
        {
            var s = await NewAsync(h => [ArchiveSource.Of(typeof(Role), [RoleLine(h), Json(role(h))])]);
            scenarios.Add(s);

            var job = await RunToEndAsync(s);

            job.State.Should().Be(TenantImportState.Failed, what);
            job.Message.Should().Be(Fixed(TenantImportMessages.ReachRow), what);
            job.Sources.Should().OnlyContain(p => p.Done == 0, what);
            (await RolesAsync(s.Handle)).Should().BeEmpty($"{what}: the good role shares its chunk with the bad one");
        }

        await using var session = Store.QuerySession();
        (await session.LoadAsync<Role>(SystemRoles.SuperAdminRoleId, Ct))!.TenantSlug.Should().BeNull("the built in role was not overwritten");
        (await session.LoadAsync<Role>(SystemRoles.UserRoleId, Ct))!.TenantSlug.Should().BeNull();
        scenarios.Should().HaveCount(cases.Count);
    }

    [Fact]
    public async Task A_role_of_the_handle_with_its_own_capabilities_and_a_flag_that_is_checked_at_read_is_written()
    {
        var s = await NewAsync(h => [ArchiveSource.Of(typeof(Role), [
            Json(new Role { Id = Guid.NewGuid(), Name = $"editor-{Guid.NewGuid():N}", TenantSlug = h, Invitable = true, SystemCapabilities = ["manage_content"] })])]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        (await RolesAsync(s.Handle)).Should().ContainSingle().Which.IsPlatform.Should().BeFalse();
    }

    [Fact]
    public async Task A_group_that_names_SuperAdmin_or_a_role_with_a_platform_capability_ends_the_job_and_grants_nothing()
    {
        var capable = await PlatformRoleAsync($"capable-{Guid.NewGuid():N}", SystemCapabilities.ManageTenants);
        var user = Guid.NewGuid();
        var cases = new Dictionary<string, Guid>
        {
            ["SuperAdmin"] = SystemRoles.SuperAdminRoleId,
            ["a role that carries a platform capability"] = capable,
        };

        foreach (var (what, roleId) in cases)
        {
            var s = await NewAsync(h => [ArchiveSource.Of(typeof(UserGroup), [
                Json(new UserGroup { Id = Guid.NewGuid(), Name = "plain", RoleIds = [] }),
                Json(new UserGroup { Id = Guid.NewGuid(), Name = "grants", UserIds = [user], RoleIds = [roleId] })])]);

            var job = await RunToEndAsync(s);

            job.State.Should().Be(TenantImportState.Failed, what);
            job.Message.Should().Be(Fixed(TenantImportMessages.ReachRow), what);
            await using var session = Store.QuerySession(s.Handle);
            (await session.Query<UserGroup>().ToListAsync(Ct)).Should().BeEmpty($"{what}: no group was written, so nothing is granted");
        }
    }

    [Fact]
    public async Task A_group_of_roles_with_no_platform_capability_and_a_group_with_none_are_written()
    {
        var plain = await PlatformRoleAsync($"plain-{Guid.NewGuid():N}");
        var s = await NewAsync(h => [ArchiveSource.Of(typeof(UserGroup), [
            Json(new UserGroup { Id = Guid.NewGuid(), Name = "none", RoleIds = [] }),
            Json(new UserGroup { Id = Guid.NewGuid(), Name = "plain", RoleIds = [plain, Guid.NewGuid()] })])]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        await using var session = Store.QuerySession(s.Handle);
        (await session.Query<UserGroup>().ToListAsync(Ct)).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_workflow_definition_is_written_with_no_one_as_its_last_saver()
    {
        var saver = Guid.NewGuid();
        var s = await NewAsync(h => [ArchiveSource.Of(typeof(WorkflowDefinition), [
            Json(new WorkflowDefinition
            {
                Id = Guid.NewGuid(), Name = "scheduled", TriggerContentType = "page", TriggerEvent = "Created", Enabled = true,
                LastSavedBy = saver, LastSavedInTenant = h,
            })])], enableWorkflows: true);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        await using var session = Store.QuerySession(s.Handle);
        var stored = (await session.Query<WorkflowDefinition>().ToListAsync(Ct)).Should().ContainSingle().Which;
        stored.LastSavedBy.Should().BeNull("a scheduled run acts as the last saver, and an import is no save by a person");
        stored.LastSavedInTenant.Should().BeNull();
        stored.Enabled.Should().BeTrue("the request kept workflows enabled");
    }

    [Fact]
    public async Task A_file_that_carries_a_secret_an_export_never_writes_is_imported_blank_and_counted()
    {
        var s = await NewAsync(h => [
            ArchiveSource.Of(typeof(EmailSettings), [Json(new EmailSettings { Id = EmailSettings.IdForTenant(h), TenantSlug = h, ProtectedApiKey = "SECRETMAILKEY", FromAddress = "from@example.test" })]),
            ArchiveSource.Of(typeof(CdnPurgeSettings), [Json(new CdnPurgeSettings { Id = CdnPurgeSettings.IdForTenant(h), TenantSlug = h, ProtectedToken = "SECRETCDNTOKEN" })]),
            ArchiveSource.Of(typeof(TenantSettings), [Json(new TenantSettings
            {
                Id = TenantSettings.IdForTenant(h), TenantSlug = h, Values = new() { [MailKey] = "from@example.test" }, ProtectedValues = new() { ["storage.key"] = "SECRETSTORAGE" },
            })]),
        ]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        job.Warnings[TenantImportRedaction.Blanked].Should().Be(3);
        await using var session = Store.QuerySession();
        var mail = (await session.LoadAsync<EmailSettings>(EmailSettings.IdForTenant(s.Handle), Ct))!;
        mail.ProtectedApiKey.Should().BeEmpty();
        mail.FromAddress.Should().Be("from@example.test");
        (await session.LoadAsync<CdnPurgeSettings>(CdnPurgeSettings.IdForTenant(s.Handle), Ct))!.ProtectedToken.Should().BeEmpty();
        var settings = (await session.LoadAsync<TenantSettings>(TenantSettings.IdForTenant(s.Handle), Ct))!;
        settings.ProtectedValues.Should().BeEmpty();
        settings.Values.Should().ContainKey(MailKey);
    }

    [Fact]
    public async Task A_workflow_execution_log_is_marked_redacted_by_the_writer_and_holds_nothing_of_what_a_file_captured()
    {
        var unredacted = Guid.NewGuid();
        var marked = Guid.NewGuid();
        var s = await NewAsync(h => [ArchiveSource.Of(typeof(WorkflowExecutionLog),
        [
            Json(new WorkflowExecutionLog
            {
                Id = unredacted, WorkflowId = Guid.NewGuid(), Redacted = false,
                Actions = [new ActionExecutionLog
                {
                    ActionType = "Webhook", ResolvedParameters = new() { ["Url"] = "https://example.invalid/hook?k=SECRETLOGURL", ["Status"] = "Published" },
                    ErrorMessage = "failed with SECRETLOGERROR",
                }],
            }),
            Json(new WorkflowExecutionLog
            {
                Id = marked, WorkflowId = Guid.NewGuid(), Redacted = true,
                Actions = [new ActionExecutionLog
                {
                    ActionType = "Webhook", ResolvedParameters = new() { ["Secret"] = "SECRETLOGKEY", ["Status"] = "Published" },
                }],
            }),
        ])]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        await using var session = Store.QuerySession(s.Handle);

        // The export redactor empties what a log not yet redacted captured, and the writer then marks it, so no pass is left to do it.
        var first = (await session.LoadAsync<WorkflowExecutionLog>(unredacted, Ct))!;
        first.Redacted.Should().BeTrue();
        var action = first.Actions.Should().ContainSingle().Which;
        action.ResolvedParameters.Should().BeEmpty();
        action.ErrorMessage.Should().BeNull();

        // A log already marked keeps its parameters, except a credential-named one, which the redactor blanks.
        var second = (await session.LoadAsync<WorkflowExecutionLog>(marked, Ct))!;
        second.Redacted.Should().BeTrue();
        second.Actions.Single().ResolvedParameters["Status"].Should().Be("Published");
        JsonSerializer.Serialize(new[] { first, second }).Should().NotContain("SECRETLOG");
    }

    [Fact]
    public async Task A_credential_header_in_a_request_definition_of_a_file_is_imported_blank_and_counted()
    {
        var s = await NewAsync(h => [ArchiveSource.Of(typeof(RequestDefinition), [Json(new RequestDefinition
        {
            Id = Guid.NewGuid(), Name = "r", Slug = $"r-{Guid.NewGuid():N}", ConnectorSlug = "c", PathTemplate = "/x",
            HeaderTemplates = new() { ["Authorization"] = "Bearer SECRETHEADER", ["Accept"] = "text/plain" },
        })])]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        job.Warnings[TenantImportRedaction.Blanked].Should().Be(1);
        await using var session = Store.QuerySession(s.Handle);
        var stored = (await session.Query<RequestDefinition>().ToListAsync(Ct)).Should().ContainSingle().Which;
        stored.HeaderTemplates["Authorization"].Should().BeEmpty();
        stored.HeaderTemplates["Accept"].Should().Be("text/plain");
    }

    [Fact]
    public async Task A_settings_value_the_tenant_route_would_refuse_ends_the_job_with_a_fixed_sentence_and_writes_nothing()
    {
        var bad = new Dictionary<string, (string Key, string Value)>
        {
            ["an http URL"] = (UrlKey, "http://files.tenant.example/"),
            ["a scheme that is not http"] = (UrlKey, "ftp://files.tenant.example/"),
            ["a value over the length limit"] = (UrlKey, "https://example.test/" + new string('x', 2048)),
            ["a mailbox of two addresses"] = (MailKey, "a@example.test,b@example.test"),
            ["a mailbox that is not an address"] = (MailKey, "not an address"),
        };
        var scenarios = new List<Scenario>();

        foreach (var (what, (key, value)) in bad)
        {
            var s = await NewAsync(h => [ArchiveSource.Of(typeof(TenantSettings), [Json(new TenantSettings
            {
                Id = TenantSettings.IdForTenant(h), TenantSlug = h, Values = new() { [MailKey] = "ok@example.test", [key] = value + Marker },
            })])]);
            scenarios.Add(s);
            var job = await RunToEndAsync(s);

            job.State.Should().Be(TenantImportState.Failed, what);
            job.Message.Should().Be(Fixed(TenantImportMessages.SettingsValue), what);
            await using var session = Store.QuerySession();
            (await session.LoadAsync<TenantSettings>(TenantSettings.IdForTenant(s.Handle), Ct)).Should().BeNull($"{what}: the row was not written");
        }

        await AssertNoArchiveTextAsync([.. scenarios]);
    }

    [Fact]
    public async Task A_settings_value_that_fits_is_written_and_one_no_enabled_module_declares_is_left_out_and_counted()
    {
        var s = await NewAsync(h => [ArchiveSource.Of(typeof(TenantSettings), [Json(new TenantSettings
        {
            Id = TenantSettings.IdForTenant(h), TenantSlug = h,
            Values = new() { [MailKey] = "from@example.test", [UrlKey] = "https://files.tenant.example/", ["nobody:declares"] = "left out", [TenantSettings.ValueKey("Files.S3", "ServiceUrl")] = "https://evil.example" },
        })])]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        job.Warnings[TenantImportSettingsRules.Dropped].Should().Be(2, "an undeclared key and a key a tenant may not override");
        await using var session = Store.QuerySession();
        var settings = (await session.LoadAsync<TenantSettings>(TenantSettings.IdForTenant(s.Handle), Ct))!;
        settings.Values.Keys.Should().BeEquivalentTo([MailKey, UrlKey]);
    }

    // ---------------------------------------------------------------- the background passes and the gate

    private async Task<Dictionary<string, string>> SnapshotAsync(string handle)
    {
        var inventory = Walker.Inventory();
        var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in inventory.Sources.Where(x => x.DocumentType is not null && CoreTenantImportPolicies.Decide(x, inventory.ExportPolicyOf(x)).WritesRows))
        {
            var page = await source.ReadRawPageAsync(Store, handle, null, 10_000, Ct);
            var text = string.Join('\n', page.Lines.Select(Convert.ToBase64String));
            snapshot[source.Name] = $"{page.Lines.Count}:{TenantImportTestArchive.Sha(System.Text.Encoding.UTF8.GetBytes(text))}";
        }

        return snapshot;
    }

    [Fact]
    public async Task Background_passes_over_a_suspended_import_target_change_nothing_the_import_wrote()
    {
        var (handle, file, path) = await ExportAndEraseAsync("passes-mark");
        var s = await CreateJobAsync(handle, file, path, enableWorkflows: true);
        Runner.AfterChunk = n => n >= 6 ? throw new InvalidOperationException("the run is killed") : Task.CompletedTask;
        try
        {
            var killed = async () => await Runner.RunAsync(handle, s.JobId, TimeSpan.FromMinutes(5), Ct);
            await killed.Should().ThrowAsync<TenantImportRetryException>();
        }
        finally
        {
            Runner.AfterChunk = null;
        }

        var job = await JobAsync(s);
        job.State.Should().Be(TenantImportState.Running);
        job.Sources.Sum(p => p.Done).Should().BeGreaterThan(0);
        job.Sources.Should().Contain(p => !p.Finished, "the import is part way");
        var before = await SnapshotAsync(handle);
        before.Should().NotBeEmpty();
        before.Values.Should().Contain(v => !v.StartsWith("0:"));

        // The fixture takes these services out of the host, so each is built from the host's own registrations.
        var now = DateTimeOffset.UtcNow;
        await Make<barakoCMS.Features.Workflows.Outbox.OutboxSender>().SweepAllTenantsAsync(now, Ct);
        await Make<barakoCMS.Features.Workflows.Actions.BuildHookSweepService>().SweepAllTenantsAsync(Ct);
        await Make<barakoCMS.Features.Workflows.WorkflowRunRetentionService>().TrySweepAllTenantsAsync(now, Ct);
        await Make<barakoCMS.Features.WebhookDeliveries.WebhookDeliveryRetentionService>().SweepAllTenantsAsync(now, Ct);
        await Make<barakoCMS.Infrastructure.Retention.DeletedObjectRetentionService>().SweepAsync(now, Ct);
        await Make<barakoCMS.Features.Workflows.WorkflowCredentialMigrationService>().ProtectAllTenantsAsync(Ct);
        await Make<barakoCMS.Infrastructure.Security.SecretRewrapService>().RewrapAllAsync(Ct);
        await Make<barakoCMS.Features.Workflows.WorkflowRunner>().RunOnceAsync(Ct);
        await Make<barakoCMS.Features.Workflows.WorkflowExecutionLogRedactionService>().RedactAllTenantsAsync(Ct);
        await (Host.Services.GetService<CdnPurgeSender>() ?? Make<CdnPurgeSender>()).SweepAllTenantsAsync(now, Ct);

        (await SnapshotAsync(handle)).Should().Equal(before, "what an import wrote is the same after every pass that visits a suspended handle");
        await using var session = Store.QuerySession(handle);
        (await session.Query<PendingCdnPurge>().CountAsync(Ct)).Should().Be(0);
        (await session.Query<OutboxMessage>().CountAsync(Ct)).Should().Be(0);
        (await session.Query<PendingBuild>().CountAsync(Ct)).Should().Be(0);
        (await TenantOfAsync(handle)).Status.Should().Be(TenantStatus.Suspended);

        var done = await RunToEndAsync(s);
        done.State.Should().Be(TenantImportState.Completed, done.Message);
    }

    [Fact]
    public async Task The_real_row_writer_is_registered_and_open()
    {
        var production = _fixture.Services.GetRequiredService<ITenantImportWriter>();

        production.Should().BeOfType<TenantImportRowWriter>("the row writer is what a host registers");
        production.Available.Should().BeTrue("the writer writes entries with their streams and tokens too");
        new TenantImportRowWriter(Store, TimeProvider.System).Available.Should().BeTrue("open unless a seam closes it");
    }

    private sealed class CapturingSink(ConcurrentQueue<string> lines) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => lines.Enqueue($"{logEvent.RenderMessage()} {logEvent.Exception}");
    }
}
