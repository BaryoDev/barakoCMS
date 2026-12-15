using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using barakoCMS.Features.Tenants;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The runner of a tenant import (#897). A job is made by <see cref="TenantImportService.CreateAsync"/> from an
/// archive built in the test, and the runs are driven by calling the runner, with the queue switched off for the job, so
/// nothing else works on a job while a test reads it. The writer is a test double that inserts the rows it is given and
/// counts the chunks it saw. Nothing can start an import through a route in this pass.
/// </summary>
[Collection("IntegrationSerial")]
public class TenantImportRunnerTests : IAsyncLifetime
{
    private const string Marker = "ARCHIVEMARKER";

    private static readonly JsonSerializerOptions RowJson = new(JsonSerializerDefaults.Web);

    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _handles = [];
    private readonly List<Guid> _users = [];
    private readonly Dictionary<string, string?> _overrides = [];
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly TestWriter _writer = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"barako-import-run-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program>? _host;

    public TenantImportRunnerTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ImportDir => Directory.CreateDirectory(Path.Combine(_root, "import")).FullName;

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

    /// <summary>A setting for the host this test builds. Takes effect only before the first use of the host.</summary>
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
            builder.ConfigureServices(services =>
            {
                // Serilog owns logging in the host and reads sinks from the container, so a plain ILoggerProvider never sees a line.
                services.AddSingleton<ILogEventSink>(new CapturingSink(_logs));
                services.RemoveAll<ITenantImportWriter>();
                services.AddSingleton<ITenantImportWriter>(_writer);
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
                    partition.DeleteWhere<UrlRedirect>(x => x.Id != Guid.Empty);
                    partition.DeleteWhere<BlockPreset>(x => x.Id != Guid.Empty);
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

    private sealed record SourceSpec(Type Type, List<List<string>> Parts);

    private sealed record Scenario(string Handle, string File, string Path, Guid JobId, Guid UserId, List<string> RedirectIds, List<SourceSpec> Sources);

    private static string RedirectLine(string handle, string id, int i, string text = "") =>
        $"{{\"Id\":\"{id}\",\"FromPath\":\"/{handle}/{i}{text}\",\"ToPath\":\"/to\",\"Permanent\":false,\"Note\":null,\"CreatedAt\":\"2026-01-01T00:00:00Z\"}}";

    private static string PresetLine(string id, int i) =>
        $"{{\"Id\":\"{id}\",\"Name\":\"preset {i}\",\"BlockType\":\"hero\",\"Props\":{{}},\"UpdatedAt\":\"2026-01-01T00:00:00+00:00\"}}";

    /// <summary>Two presets in one part and seven redirects in parts of three, three and one: with a chunk of two rows, six chunks.</summary>
    private static (List<SourceSpec> Sources, List<string> RedirectIds) DefaultSources(string handle)
    {
        var redirectIds = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid().ToString()).ToList();
        var redirects = redirectIds.Select((id, i) => RedirectLine(handle, id, i)).ToList();
        var presets = Enumerable.Range(0, 2).Select(i => PresetLine(Guid.NewGuid().ToString(), i)).ToList();
        return ([
            new SourceSpec(typeof(BlockPreset), [presets]),
            new SourceSpec(typeof(UrlRedirect), [redirects[..3], redirects[3..6], redirects[6..]]),
        ], redirectIds);
    }

    /// <summary>
    /// An archive as the export writes one, built by hand so a test chooses the parts. <paramref name="tamper"/> changes the bytes
    /// that go into a part after the manifest has taken its hash, which is how a damaged archive is made.
    /// </summary>
    private string WriteArchive(
        string handle, IEnumerable<SourceSpec> sources, string file, string? tenantName = null, Func<string, byte[], byte[]>? tamper = null,
        Func<string, int, int>? declaredRows = null)
    {
        var inventory = Walker.Inventory();
        var entries = new List<(string Path, byte[] Data, byte[] Original)>();
        var listed = new JsonArray();
        foreach (var spec in sources)
        {
            var source = inventory.Sources.Single(s => s.DocumentType == spec.Type);
            var parts = new JsonArray();
            for (var i = 0; i < spec.Parts.Count; i++)
            {
                var original = Encoding.UTF8.GetBytes(string.Concat(spec.Parts[i].Select(l => l + "\n")));
                var path = $"data/{TenantExportPaths.SourceFolder(source.Name)}/part-{i + 1:D4}.ndjson";
                entries.Add((path, tamper?.Invoke(path, original) ?? original, original));
                parts.Add(new JsonObject
                {
                    ["path"] = path, ["rows"] = declaredRows?.Invoke(path, spec.Parts[i].Count) ?? spec.Parts[i].Count, ["bytes"] = original.Length, ["sha256"] = Sha(original),
                });
            }

            listed.Add(new JsonObject
            {
                ["name"] = source.Name,
                ["documentType"] = source.DocumentType!.FullName,
                ["keyKind"] = source.Key.ToString(),
                ["mode"] = inventory.ExportPolicyOf(source)!.Mode.ToString(),
                ["rows"] = spec.Parts.Sum(p => p.Count),
                ["parts"] = parts,
            });
        }

        var manifest = new JsonObject
        {
            ["format"] = TenantExportArchive.Format,
            ["formatVersion"] = TenantExportArchive.FormatVersion,
            ["coreVersion"] = barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion(),
            ["tenant"] = new JsonObject { ["handle"] = handle, ["name"] = tenantName ?? "Imported tenant", ["status"] = "Suspended", ["partitionId"] = handle },
            ["consistent"] = true,
            ["includesAudit"] = false,
            ["sources"] = listed,
            ["notExported"] = new JsonArray(),
            ["files"] = new JsonObject { ["count"] = 0, ["bytes"] = 0, ["missingCount"] = 0 },
            ["entries"] = new JsonArray([.. entries.Select(e => (JsonNode)new JsonObject
            {
                ["path"] = e.Path, ["bytes"] = e.Original.Length, ["sha256"] = Sha(e.Original),
            })]),
        };

        var target = Path.Combine(ImportDir, file);
        File.Delete(target);
        using (var stream = File.Create(target))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var (path, data, _) in entries)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(data);
            }

            using var manifestEntry = zip.CreateEntry("manifest.json").Open();
            manifestEntry.Write(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
        }

        return target;
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string NewHandle() => $"ir-{Guid.NewGuid():N}"[..16];

    private async Task<Guid> RequesterAsync(string handle)
    {
        var id = Guid.NewGuid();
        _users.Add(id);
        await using var session = Store.LightweightSession();
        session.Store(new User
        {
            Id = id, Username = $"ir-{id:n}"[..14], Email = $"ir-{id:n}@example.com", RoleIds = [SystemRoles.SuperAdminRoleId],
        });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    /// <summary>Builds the archive, plans it and creates the job, the claim included. Nothing is run.</summary>
    private async Task<Scenario> NewAsync(
        Func<string, (List<SourceSpec> Sources, List<string> RedirectIds)>? shape = null, string? tenantName = null,
        Func<string, byte[], byte[]>? tamper = null, bool enableWorkflows = false, Func<string, int, int>? declaredRows = null)
    {
        var handle = NewHandle();
        _handles.Add(handle);
        var (sources, redirectIds) = (shape ?? DefaultSources)(handle);
        var file = $"{handle}.tenant-export.zip";
        var path = WriteArchive(handle, sources, file, tenantName, tamper, declaredRows);
        var user = await RequesterAsync(handle);
        var planned = await TenantImportPlans.PlanAsync(
            path, handle, TenantImportHandleState.Free, TenantExportOptions.From(Config), Walker, Ct);
        planned.Accepted.Should().BeTrue(string.Join("; ", planned.Plan.Refusals));
        var created = await Service.CreateAsync(handle, file, enableWorkflows, planned, user, "import-test", Ct);
        created.Kind.Should().Be(TenantImportCreateKind.Created);
        return new Scenario(handle, file, path, created.Job!.Id, user, redirectIds, sources);
    }

    // ---------------------------------------------------------------- reads

    private async Task<TenantImportJob> JobAsync(Scenario s) => (await Service.FindAsync(s.Handle, s.JobId, Ct))!;

    private async Task<Tenant> TenantOfAsync(string handle)
    {
        await using var session = Store.QuerySession();
        return await session.Query<Tenant>().FirstAsync(t => t.Slug == handle, Ct);
    }

    private async Task<int> RowsAsync<T>(string handle) where T : class
    {
        await using var session = Store.QuerySession(handle);
        return await session.Query<T>().CountAsync(Ct);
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

    private async Task WriteJobAsync(Scenario s, Action<TenantImportJob> change)
    {
        await using var session = Store.LightweightSession(s.Handle);
        var job = (await session.LoadAsync<TenantImportJob>(s.JobId, Ct))!;
        change(job);
        session.Store(job);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>The same job run to the end, one slice at a time, the way the queue would. Bounded.</summary>
    private async Task<TenantImportJob> RunToEndAsync(Scenario s, TimeSpan? budget = null)
    {
        for (var slice = 0; slice < 60; slice++)
        {
            if (!await Runner.RunAsync(s.Handle, s.JobId, budget ?? TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        return await JobAsync(s);
    }

    private static string Fixed(string reason) => TenantImportMessages.Stopped(reason);

    // ---------------------------------------------------------------- the claim

    [Fact]
    public async Task The_claim_the_job_and_the_queued_run_commit_together()
    {
        // A worker of the host would meet the queued run, so it finds a writer that is not available and stops the job.
        _writer.Available = false;
        var handle = NewHandle();
        _handles.Add(handle);
        var (sources, _) = DefaultSources(handle);
        var path = WriteArchive(handle, sources, $"{handle}.zip");
        var user = await RequesterAsync(handle);
        var planned = await TenantImportPlans.PlanAsync(
            path, handle, TenantImportHandleState.Free, TenantExportOptions.From(Config), Walker, Ct);
        var service = Host.Services.GetRequiredService<TenantImportService>();
        service.EnqueueRuns = true;
        service.BeforeCreateSave = () => throw new InvalidOperationException("before the save");

        var failed = async () => await service.CreateAsync(handle, $"{handle}.zip", false, planned, user, "import-test", Ct);

        await failed.Should().ThrowAsync<InvalidOperationException>();
        (await Walker.CountAsync(handle, Ct)).Counts.Single(c => c.Name == typeof(TenantImportJob).FullName).Rows.Should().Be(0, "nothing was saved");
        await using (var registry = Store.QuerySession())
        {
            (await registry.Query<Tenant>().CountAsync(t => t.Slug == handle, Ct)).Should().Be(0, "no claim without a job");
        }

        await using (var queue = Store.QuerySession(handle))
        {
            (await queue.Query<barakoCMS.Models.JobRecord>().CountAsync(r => r.CommandType.Contains("TenantImportCommand"), Ct)).Should().Be(0);
        }

        service.BeforeCreateSave = null;
        var created = await service.CreateAsync(handle, $"{handle}.zip", false, planned, user, "import-test", Ct);

        created.Kind.Should().Be(TenantImportCreateKind.Created);
        var row = await TenantOfAsync(handle);
        row.Status.Should().Be(TenantStatus.Suspended);
        created.Job!.TenantRowId.Should().Be(row.Id);
        (await Service.FindAsync(handle, created.Job.Id, Ct)).Should().NotBeNull();
        (await QueuedRunsAsync(handle, created.Job.Id)).Should().BeGreaterThan(0, "the run was queued in the same save");
    }

    // ---------------------------------------------------------------- the whole import

    [Fact]
    public async Task A_finished_job_makes_the_requester_administrator_activates_the_tenant_and_writes_completed_once()
    {
        var s = await NewAsync(enableWorkflows: true);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        job.Phase.Should().Be(TenantImportPhase.Activate);
        job.Message.Should().BeNull();
        job.FinishedAt.Should().NotBeNull();
        job.Sources.Should().NotBeEmpty();
        job.Sources.Should().OnlyContain(p => p.Finished && p.Done == p.Total && p.PartsDone == p.PartsTotal && p.RowsInPart == 0);
        (await RowsAsync<UrlRedirect>(s.Handle)).Should().Be(7);
        (await RowsAsync<BlockPreset>(s.Handle)).Should().Be(2);
        _writer.ChunkSizes.Should().Equal(2, 2, 1, 2, 1, 1);

        (await TenantOfAsync(s.Handle)).Status.Should().Be(TenantStatus.Active, "the tenant is live whatever status the archive had");
        await using (var session = Store.QuerySession())
        {
            var members = await session.Query<Membership>().Where(m => m.TenantSlug == s.Handle).ToListAsync(Ct);
            members.Should().ContainSingle();
            members[0].UserId.Should().Be(s.UserId);
            members[0].RoleIds.Should().Equal(SystemRoles.AdminRoleId);
            members[0].Status.Should().Be(MembershipStatus.Active);
        }

        (await AuditAsync(s.Handle, TenantImportRunner.CompletedAction)).Should().Be(1);

        // A run after the end, or a note of a failure, changes nothing and writes no second row.
        (await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(1), Ct)).Should().BeFalse();
        (await Runner.NoteFailureAsync(s.Handle, s.JobId, 1, Ct)).Should().BeFalse();
        (await AuditAsync(s.Handle, TenantImportRunner.CompletedAction)).Should().Be(1);
        (await AuditAsync(s.Handle, TenantImportRunner.FailedAction)).Should().Be(0);
        (await JobAsync(s)).State.Should().Be(TenantImportState.Completed);
    }

    [Fact]
    public async Task A_killed_run_resumes_at_its_last_closed_chunk_and_no_chunk_is_written_twice()
    {
        var s = await NewAsync();
        var saves = 0;

        // The third chunk is staged and the run dies before its save: nothing of it is committed.
        Runner.BeforeChunkSave = () => ++saves == 3 ? throw new InvalidOperationException("killed") : Task.CompletedTask;

        var killed = async () => await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);

        await killed.Should().ThrowAsync<TenantImportRetryException>();
        var midway = await JobAsync(s);
        midway.State.Should().Be(TenantImportState.Running);
        var done = midway.Sources.Sum(p => p.Done);
        done.Should().BeGreaterThan(0);
        (await RowsAsync<UrlRedirect>(s.Handle) + await RowsAsync<BlockPreset>(s.Handle)).Should().Be((int)done, "the rows and the cursor commit together");

        Runner.BeforeChunkSave = null;
        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        (await RowsAsync<UrlRedirect>(s.Handle)).Should().Be(7);
        (await RowsAsync<BlockPreset>(s.Handle)).Should().Be(2);
        _writer.Ids.Should().HaveCount(9 + 1, "one line was handed over for the chunk that died and again after the restart");
        _writer.Ids.Distinct().Should().HaveCount(9);
        _writer.Ids.GroupBy(id => id).Count(g => g.Count() > 1).Should().Be(1, "only the line of the chunk that never committed is read twice");
    }

    [Fact]
    public async Task A_job_left_Running_by_a_run_that_died_is_taken_up_by_the_next_run_of_the_handler_at_its_cursor()
    {
        // The queue hands a record whose lease ran out to the handler again. What is left to show is that the
        // handler goes on from the job and not from the record: the job is Running with a cursor in the middle.
        var s = await NewAsync();
        Runner.AfterChunk = n => n == 2 ? throw new InvalidOperationException("killed") : Task.CompletedTask;
        var killed = async () => await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);
        await killed.Should().ThrowAsync<TenantImportRetryException>();
        Runner.AfterChunk = null;
        var midway = await JobAsync(s);
        midway.State.Should().Be(TenantImportState.Running);
        midway.Sources.Sum(p => p.Done).Should().Be(4, "two chunks of two rows are closed");
        var handler = new TenantImportCommandHandler(
            Runner, Service, new ConfigurationBuilder().Build(), NullLogger<TenantImportCommandHandler>.Instance);

        await handler.ExecuteAsync(new TenantImportCommand { TenantId = s.Handle, JobId = s.JobId }, Ct);

        (await JobAsync(s)).State.Should().Be(TenantImportState.Completed);
        (await RowsAsync<UrlRedirect>(s.Handle)).Should().Be(7);
        (await RowsAsync<BlockPreset>(s.Handle)).Should().Be(2);
        _writer.Ids.Should().HaveCount(9, "the chunks that closed before the death were not written again");
        (await AuditAsync(s.Handle, TenantImportRunner.CompletedAction)).Should().Be(1);
    }

    [Fact]
    public async Task Two_runners_for_one_job_only_one_claims_it()
    {
        var s = await NewAsync();
        var inChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Runner.AfterChunk = async n =>
        {
            if (n == 1)
            {
                inChunk.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            }
        };
        var first = Task.Run(() => Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct), Ct);
        await inChunk.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var written = _writer.Ids.Count;

        var second = await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);

        second.Should().BeFalse("the second runner finds the job's lock held and does nothing");
        _writer.Ids.Should().HaveCount(written, "the second runner wrote no line");
        (await JobAsync(s)).Sources.Sum(p => p.Done).Should().Be(2, "one chunk of two rows is committed and the first runner is between chunks");

        release.SetResult();
        (await first).Should().BeFalse("the first runner went on to the end of the job in its slice");
        Runner.AfterChunk = null;
        (await JobAsync(s)).State.Should().Be(TenantImportState.Completed);
        _writer.Ids.Distinct().Should().HaveCount(9);
        _writer.Ids.Should().HaveCount(9, "no line was handed over twice");
    }

    // ---------------------------------------------------------------- cancel and conflicts

    [Fact]
    public async Task A_cancel_that_lands_between_stage_and_save_ends_the_job_Cancelled_with_no_failed_row()
    {
        var s = await NewAsync();
        Runner.BeforeChunkSave = async () =>
        {
            // What the cancel route does: a direct write of the job.
            await WriteJobAsync(s, j =>
            {
                j.State = TenantImportState.Cancelled;
                j.FinishedAt = DateTimeOffset.UtcNow;
            });
        };

        var more = await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);

        more.Should().BeFalse("a cancelled job has no work left");
        _writer.Ids.Should().NotBeEmpty("the chunk was staged");
        var job = await JobAsync(s);
        job.State.Should().Be(TenantImportState.Cancelled);
        job.Sources.Sum(p => p.Done).Should().Be(0, "the cancel lost nothing it did not write, and no chunk committed after it");
        (await RowsAsync<BlockPreset>(s.Handle)).Should().Be(0);
        (await RowsAsync<UrlRedirect>(s.Handle)).Should().Be(0);
        (await AuditAsync(s.Handle, TenantImportRunner.FailedAction)).Should().Be(0);
        (await TenantOfAsync(s.Handle)).Status.Should().Be(TenantStatus.Suspended);
    }

    [Fact]
    public async Task A_version_conflict_that_is_not_a_cancel_is_read_again_once_and_then_fails_with_a_fixed_sentence()
    {
        // Once: the chunk is read again from the stored cursor and commits, and no row is written twice. The write lands on the
        // second chunk, which stops inside a part, so the reader the run kept is ahead of the cursor the job holds and has to be
        // opened again.
        var once = await NewAsync();
        var calls = 0;
        Runner.BeforeChunkSave = async () =>
        {
            if (++calls == 2)
            {
                await WriteJobAsync(once, j => j.Message = "somebody wrote the job");
            }
        };

        var job = await RunToEndAsync(once);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        (await RowsAsync<UrlRedirect>(once.Handle)).Should().Be(7);
        (await RowsAsync<BlockPreset>(once.Handle)).Should().Be(2);

        // Every time: the second read is not a cancel either, so the job stops with a fixed sentence and commits nothing of that chunk.
        var always = await NewAsync();
        Runner.BeforeChunkSave = () => WriteJobAsync(always, j => j.Message = $"written {Guid.NewGuid()}");

        var stopped = await RunToEndAsync(always);

        stopped.State.Should().Be(TenantImportState.Failed);
        stopped.Message.Should().Be(Fixed(TenantImportMessages.Conflict));
        stopped.Sources.Sum(p => p.Done).Should().Be(0);
        (await RowsAsync<BlockPreset>(always.Handle)).Should().Be(0);
        (await AuditAsync(always.Handle, TenantImportRunner.FailedAction)).Should().Be(1);
    }

    // ---------------------------------------------------------------- failures

    [Fact]
    public async Task A_failed_chunk_leaves_the_handle_suspended_and_fails_the_job_with_a_fixed_sentence()
    {
        var s = await NewAsync();
        var third = 0;
        _writer.Throw = _ => ++third == 5 ? new JsonException($"bad row {Marker}") : null;

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.BadRow));
        job.Message.Should().Contain("POST /api/tenants/{handle}/erase", "the way out is named");
        (await RowsAsync<BlockPreset>(s.Handle)).Should().Be(2, "what the closed chunks wrote stays");
        (await TenantOfAsync(s.Handle)).Status.Should().Be(TenantStatus.Suspended, "the handle goes live only when every row is in");
        await using (var session = Store.QuerySession())
        {
            (await session.Query<Membership>().CountAsync(m => m.TenantSlug == s.Handle, Ct)).Should().Be(0, "no administrator until every row is in");
        }

        (await AuditAsync(s.Handle, TenantImportRunner.FailedAction)).Should().Be(1);
        (await AuditAsync(s.Handle, TenantImportRunner.CompletedAction)).Should().Be(0);
    }

    [Fact]
    public async Task A_row_with_a_duplicate_id_or_bad_json_leaves_no_archive_text_in_the_job_record_last_error_or_the_logs()
    {
        var duplicate = await NewAsync(h => Marked(h, "d"));
        var badJson = await NewAsync(h => Marked(h, "j"));
        var unknown = await NewAsync(h => Marked(h, "u"));
        var outside = await NewAsync(h => Marked(h, "o"));
        var handler = new TenantImportCommandHandler(
            Runner, Service, new ConfigurationBuilder().Build(), NullLogger<TenantImportCommandHandler>.Instance);
        _writer.Throw = line => line.Handle switch
        {
            var h when h == duplicate.Handle => new InvalidOperationException(
                $"duplicate {Marker}", new Npgsql.PostgresException($"duplicate key {Marker}", "ERROR", "ERROR", "23505", $"Key (id)=({Marker}) exists.")),
            var h when h == badJson.Handle => new JsonException($"The JSON value could not be converted. Path: $.{Marker}prop", Marker, 1, 1),
            var h when h == outside.Handle => null,
            _ => new IOException($"the disk of {Marker} is gone"),
        };

        await handler.ExecuteAsync(new TenantImportCommand { TenantId = duplicate.Handle, JobId = duplicate.JobId }, Ct);
        await handler.ExecuteAsync(new TenantImportCommand { TenantId = badJson.Handle, JobId = badJson.JobId }, Ct);
        var thrown = async () => await handler.ExecuteAsync(new TenantImportCommand { TenantId = unknown.Handle, JobId = unknown.JobId }, Ct);

        // An exception that is not the writer's, from outside the chunk: the run logs its type and nothing it says.
        Runner.BeforeActivate = () => throw new InvalidOperationException($"outside the chunk {Marker}");
        var escaped = async () => await Runner.RunAsync(outside.Handle, outside.JobId, TimeSpan.FromMinutes(5), Ct);
        (await escaped.Should().ThrowAsync<TenantImportRetryException>()).Which.Message.Should().Be(TenantImportMessages.Retrying);
        Runner.BeforeActivate = null;
        _logs.Should().Contain(l => l.Contains("had a run fail") && l.Contains(nameof(InvalidOperationException)), "the line is captured");

        // What the queue would store as the last error, and log, is the type and message of what the handler throws.
        var retry = (await thrown.Should().ThrowAsync<TenantImportRetryException>()).Which;
        retry.Message.Should().Be(TenantImportMessages.Retrying);
        retry.InnerException.Should().BeNull();
        retry.ToString().Should().NotContain(Marker);

        var first = await JobAsync(duplicate);
        first.State.Should().Be(TenantImportState.Failed);
        first.Message.Should().Be(Fixed(TenantImportMessages.DuplicateRow));
        var second = await JobAsync(badJson);
        second.State.Should().Be(TenantImportState.Failed);
        second.Message.Should().Be(Fixed(TenantImportMessages.BadRow));
        var third = await JobAsync(unknown);
        third.State.Should().Be(TenantImportState.Running, "a failure that may pass is retried and not decided");
        third.Message.Should().Be(TenantImportMessages.Retrying);
        foreach (var job in new[] { first, second, third })
        {
            JsonSerializer.Serialize(job).Should().NotContain(Marker);
        }

        await using (var session = Store.QuerySession())
        {
            var audit = await session.Query<AuditEvent>()
                .Where(a => a.TargetId == duplicate.Handle || a.TargetId == badJson.Handle || a.TargetId == unknown.Handle).ToListAsync(Ct);
            audit.Should().NotBeEmpty();
            JsonSerializer.Serialize(audit).Should().NotContain(Marker);
        }

        _logs.Should().NotBeEmpty();
        string.Join('\n', _logs).Should().NotContain(Marker, "a log line holds the type name of an exception and never its text");
    }

    /// <summary>An archive whose rows carry the marker in a property name, an id, a path and a value.</summary>
    private static (List<SourceSpec> Sources, List<string> RedirectIds) Marked(string handle, string tag)
    {
        var id = Guid.NewGuid().ToString();
        var line = $"{{\"Id\":\"{id}\",\"FromPath\":\"/{handle}/{Marker}{tag}\",\"ToPath\":\"/{Marker}\",\"{Marker}prop\":\"{Marker}\"}}";
        return ([new SourceSpec(typeof(UrlRedirect), [[line]])], [id]);
    }

    [Fact]
    public async Task A_run_that_closes_a_chunk_and_then_fails_is_retried_from_that_chunk_and_fails_at_the_attempt_limit()
    {
        var s = await NewAsync();
        var handler = new TenantImportCommandHandler(
            Runner, Service, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:MaxAttempts"] = "2" }).Build(),
            NullLogger<TenantImportCommandHandler>.Instance);
        Runner.AfterChunk = _ => throw new InvalidOperationException($"fails after the chunk {Marker}");
        var command = new TenantImportCommand { TenantId = s.Handle, JobId = s.JobId };

        var first = async () => await handler.ExecuteAsync(command, Ct);
        await first.Should().ThrowAsync<TenantImportRetryException>();
        var afterFirst = await JobAsync(s);
        var second = async () => await handler.ExecuteAsync(command, Ct);
        await second.Should().ThrowAsync<TenantImportRetryException>();
        var afterSecond = await JobAsync(s);

        afterFirst.State.Should().Be(TenantImportState.Running);
        afterFirst.FailedRuns.Should().Be(1);
        afterFirst.Message.Should().Be(TenantImportMessages.Retrying);
        afterFirst.Sources.Sum(p => p.Done).Should().Be(2, "the chunk that closed stays closed");
        afterSecond.State.Should().Be(TenantImportState.Failed, "the second attempt is the last");
        afterSecond.Message.Should().Be(Fixed(TenantImportMessages.Failed));
        afterSecond.Sources.Sum(p => p.Done).Should().Be(4, "the second run went on from the first chunk and closed one more");
        _writer.Ids.Distinct().Should().HaveCount(_writer.Ids.Count, "no line was handed over twice");
        (await AuditAsync(s.Handle, TenantImportRunner.FailedAction)).Should().Be(1);

        // A failure noted for a final job changes nothing.
        (await Runner.NoteFailureAsync(s.Handle, s.JobId, 1, Ct)).Should().BeFalse();
        (await AuditAsync(s.Handle, TenantImportRunner.FailedAction)).Should().Be(1);
    }

    // ---------------------------------------------------------------- the file

    [Fact]
    public async Task A_changed_manifest_a_changed_length_or_a_missing_file_fails_the_job_before_another_chunk()
    {
        // Changed manifest: the same length as far as the job knows, so only the hash tells.
        var manifest = await NewAsync(tenantName: "Name one");
        await MidwayAsync(manifest);
        WriteArchive(manifest.Handle, manifest.Sources, manifest.File, "Name two");
        await WriteJobAsync(manifest, j => j.ArchiveBytes = new FileInfo(manifest.Path).Length);
        await StopsBeforeAnotherChunkAsync(manifest, TenantImportMessages.Changed);

        // Changed length.
        var length = await NewAsync();
        await MidwayAsync(length);
        await File.AppendAllTextAsync(length.Path, "extra", Ct);
        await StopsBeforeAnotherChunkAsync(length, TenantImportMessages.Changed);

        // Missing file.
        var missing = await NewAsync();
        await MidwayAsync(missing);
        File.Delete(missing.Path);
        await StopsBeforeAnotherChunkAsync(missing, TenantImportMessages.FileGone);
    }

    /// <summary>Runs one chunk and leaves the job Running with a cursor in the middle of the archive.</summary>
    private async Task MidwayAsync(Scenario s)
    {
        Runner.AfterChunk = _ => throw new InvalidOperationException("stop after one chunk");
        var run = async () => await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);
        await run.Should().ThrowAsync<TenantImportRetryException>();
        Runner.AfterChunk = null;
        (await JobAsync(s)).Sources.Sum(p => p.Done).Should().BeGreaterThan(0);
    }

    private async Task StopsBeforeAnotherChunkAsync(Scenario s, string reason, TenantStatus handle = TenantStatus.Suspended)
    {
        var seen = _writer.Ids.Count;
        var done = (await JobAsync(s)).Sources.Sum(p => p.Done);

        var more = await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);

        more.Should().BeFalse();
        var job = await JobAsync(s);
        job.State.Should().Be(TenantImportState.Failed, job.Message);
        job.Message.Should().Be(Fixed(reason));
        job.Sources.Sum(p => p.Done).Should().Be(done);
        _writer.Ids.Should().HaveCount(seen, "no line was handed to the writer after the file changed");
        (await TenantOfAsync(s.Handle)).Status.Should().Be(handle);
    }

    [Fact]
    public async Task A_file_swapped_for_a_link_between_runs_fails_the_job_before_it_is_opened()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "creating a link needs a privilege on Windows");
        var s = await NewAsync();
        await MidwayAsync(s);
        var real = Path.Combine(_root, "real.zip");
        File.Move(s.Path, real);
        File.CreateSymbolicLink(s.Path, real);

        await StopsBeforeAnotherChunkAsync(s, TenantImportMessages.FileGone);
    }

    // ---------------------------------------------------------------- verify

    [Fact]
    public async Task A_bad_hash_or_an_oversize_line_in_the_last_part_fails_the_job_in_the_verify_phase_before_any_chunk_is_written()
    {
        With("Tenants:Export:PartMaxBytes", "16384");

        // A byte of the last part is not the byte the manifest hashed.
        var hash = await NewAsync(tamper: (path, data) =>
        {
            if (!path.EndsWith("part-0003.ndjson", StringComparison.Ordinal))
            {
                return data;
            }

            var changed = (byte[])data.Clone();
            changed[10] ^= 1;
            return changed;
        });

        // A line over the cap, in a part whose numbers and hash are right.
        var oversize = await NewAsync(h =>
        {
            var (sources, ids) = DefaultSources(h);
            var long1 = RedirectLine(h, Guid.NewGuid().ToString(), 99, new string('x', 20_000));
            sources[1].Parts[2][0] = long1;
            return (sources, ids);
        });

        foreach (var s in new[] { hash, oversize })
        {
            var job = await RunToEndAsync(s);

            job.State.Should().Be(TenantImportState.Failed, job.Message);
            job.Message.Should().Be(Fixed(TenantImportMessages.Changed));
            job.Phase.Should().Be(TenantImportPhase.Verify, "no chunk was written");
            job.VerifiedParts.Should().Be(3, "the three parts before the last were verified");
            job.Sources.Sum(p => p.Done).Should().Be(0);
            (await RowsAsync<BlockPreset>(s.Handle)).Should().Be(0);
            (await RowsAsync<UrlRedirect>(s.Handle)).Should().Be(0);
        }

        _writer.Ids.Should().BeEmpty("the writer was handed nothing");
    }

    [Fact]
    public async Task A_chunk_ends_at_the_byte_bound_before_the_row_bound()
    {
        With("Tenants:Export:BatchSize", "500");
        With("Tenants:Export:PartMaxBytes", "16384");
        var s = await NewAsync(h =>
        {
            // Six rows of about 6,000 bytes: the byte bound closes a chunk after three rows, and the row bound is far away.
            var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid().ToString()).ToList();
            var lines = ids.Select((id, i) => RedirectLine(h, id, i, new string('x', 6000))).ToList();
            return ([new SourceSpec(typeof(UrlRedirect), [lines])], ids);
        });

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        _writer.ChunkSizes.Should().Equal(3, 3);
        (await RowsAsync<UrlRedirect>(s.Handle)).Should().Be(6);
    }

    [Fact]
    public async Task A_run_commits_one_chunk_even_when_the_archive_read_used_the_slice_budget()
    {
        var s = await NewAsync();
        var runs = 0;
        var completed = false;
        for (; runs < 60 && !completed; runs++)
        {
            var before = await JobAsync(s);
            var chunks = _writer.ChunkSizes.Count;

            var more = await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.Zero, Ct);

            var after = await JobAsync(s);
            completed = after.State == TenantImportState.Completed;
            if (before.Phase == TenantImportPhase.Write)
            {
                _writer.ChunkSizes.Count.Should().Be(chunks + 1, "a run in the write phase commits one chunk when its slice is spent");
            }

            more.Should().Be(!completed, "work left means the run asks to be queued again");
        }

        completed.Should().BeTrue("a slice of no time still moves the job on");
        runs.Should().BeLessThan(20);
    }

    // ---------------------------------------------------------------- checks of each run

    [Fact]
    public async Task A_requester_who_lost_manage_tenants_was_deleted_or_is_blocked_stops_the_job()
    {
        var cases = new Dictionary<string, Func<Scenario, Task>>
        {
            ["lost the capability"] = s => ChangeUserAsync(s, u => u.RoleIds = []),
            ["blocked"] = s => ChangeUserAsync(s, u => u.BlockedAt = DateTime.UtcNow),
            ["deleted"] = async s =>
            {
                await using var session = Store.LightweightSession();
                session.DeleteWhere<User>(u => u.Id == s.UserId);
                await session.SaveChangesAsync(Ct);
            },
        };

        foreach (var (why, change) in cases)
        {
            var s = await NewAsync();
            await MidwayAsync(s);
            await change(s);
            await StopsBeforeAnotherChunkAsync(s, TenantImportMessages.RequesterGone);
            (await AuditAsync(s.Handle, TenantImportRunner.FailedAction)).Should().Be(1, why);
        }
    }

    private async Task ChangeUserAsync(Scenario s, Action<User> change)
    {
        await using var session = Store.LightweightSession();
        var user = (await session.LoadAsync<User>(s.UserId, Ct))!;
        change(user);
        session.Store(user);
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_tenant_row_changed_during_the_import_fails_the_job()
    {
        var active = await NewAsync();
        await MidwayAsync(active);
        await ChangeTenantAsync(active, t => t.Status = TenantStatus.Active);
        await StopsBeforeAnotherChunkAsync(active, TenantImportMessages.TenantChanged, TenantStatus.Active);

        var replaced = await NewAsync();
        await MidwayAsync(replaced);
        await using (var session = Store.LightweightSession())
        {
            session.DeleteWhere<Tenant>(t => t.Slug == replaced.Handle);
            session.Store(new Tenant { Id = Guid.NewGuid(), Slug = replaced.Handle, Name = "another claim", Status = TenantStatus.Suspended });
            await session.SaveChangesAsync(Ct);
        }

        await StopsBeforeAnotherChunkAsync(replaced, TenantImportMessages.TenantChanged);
    }

    private async Task ChangeTenantAsync(Scenario s, Action<Tenant> change)
    {
        await using var session = Store.LightweightSession();
        var tenant = await session.Query<Tenant>().FirstAsync(t => t.Slug == s.Handle, Ct);
        change(tenant);
        session.Store(tenant);
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_source_the_job_started_with_that_the_host_no_longer_knows_fails_with_a_fixed_sentence()
    {
        var s = await NewAsync();
        await MidwayAsync(s);
        await WriteJobAsync(s, j => j.Sources[0].Name = "No.Such.Source");

        await StopsBeforeAnotherChunkAsync(s, TenantImportMessages.NotAccepted);
    }

    [Fact]
    public async Task A_held_erase_lock_makes_the_run_retry_and_does_not_fail_the_job()
    {
        var s = await NewAsync();
        await using (var held = await TenantWriteGuard.TakeForImportAsync(Store, s.Handle, Ct))
        {
            held.Refusal.Should().BeNull();

            var run = async () => await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);

            (await run.Should().ThrowAsync<TenantImportRetryException>()).Which.Message.Should().Be(TenantImportMessages.Retrying);
        }

        var job = await JobAsync(s);
        job.State.Should().NotBe(TenantImportState.Failed);
        job.IsFinal().Should().BeFalse();
        _writer.Ids.Should().BeEmpty();
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed, "the same job goes on once the lock is free");
    }

    [Fact]
    public async Task A_pooler_suspected_lease_stops_the_run_with_the_pooler_sentence()
    {
        With(AdvisoryLease.RefuseBehindPoolerKey, "true");
        var s = await NewAsync();
        AdvisoryLease.ForcePoolerSuspected = true;
        try
        {
            var more = await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);

            more.Should().BeFalse();
        }
        finally
        {
            AdvisoryLease.ForcePoolerSuspected = null;
        }

        var job = await JobAsync(s);
        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.NoLock));
        _writer.Ids.Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_with_a_writer_that_is_not_available_stops_before_a_row_is_written()
    {
        _fixture.Services.GetRequiredService<ITenantImportWriter>().Available.Should().BeTrue("a production host has a writer that can write");
        var s = await NewAsync();
        var runner = ActivatorUtilities.CreateInstance<TenantImportRunner>(Host.Services, (ITenantImportWriter)new TenantImportRowWriter(Store, TimeProvider.System) { Available = false });

        var more = await runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);

        more.Should().BeFalse();
        var job = await JobAsync(s);
        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.NotAvailable));
        job.VerifiedParts.Should().Be(0, "the writer is looked at before the archive is opened");
        (await RowsAsync<UrlRedirect>(s.Handle)).Should().Be(0);
        (await TenantOfAsync(s.Handle)).Status.Should().Be(TenantStatus.Suspended);
    }

    // ---------------------------------------------------------------- the queue

    [Fact]
    public async Task Nothing_is_queued_for_a_final_job()
    {
        var running = await NewAsync();
        await Service.QueueAsync(running.Handle, running.JobId, TimeSpan.FromHours(1), Ct);
        (await QueuedRunsAsync(running.Handle, running.JobId)).Should().Be(1, "a job that is not final is queued");

        foreach (var state in new[] { TenantImportState.Completed, TenantImportState.Failed, TenantImportState.Cancelled })
        {
            var s = await NewAsync();
            await WriteJobAsync(s, j => j.State = state);

            await Service.QueueAsync(s.Handle, s.JobId, null, Ct);
            var more = await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);
            var noted = await Runner.NoteFailureAsync(s.Handle, s.JobId, 1, Ct);

            more.Should().BeFalse(state.ToString());
            noted.Should().BeFalse(state.ToString());
            (await QueuedRunsAsync(s.Handle, s.JobId)).Should().Be(0, state.ToString());
            (await JobAsync(s)).State.Should().Be(state);
            (await AuditAsync(s.Handle, TenantImportRunner.FailedAction)).Should().Be(0, state.ToString());
        }
    }

    // ---------------------------------------------------------------- the audit

    [Fact]
    public async Task The_completed_and_failed_audit_rows_are_written_once_in_the_platform_audit_and_hold_nothing_from_the_archive()
    {
        var done = await NewAsync(h => Marked(h, "ok"), tenantName: $"{Marker} tenant");
        var failed = await NewAsync(h => Marked(h, "no"), tenantName: $"{Marker} tenant");
        _writer.Throw = line => line.Handle == failed.Handle ? new JsonException($"bad {Marker}") : null;

        await RunToEndAsync(done);
        await RunToEndAsync(failed);
        await Runner.RunAsync(failed.Handle, failed.JobId, TimeSpan.FromMinutes(1), Ct);

        await using var session = Store.QuerySession();
        var rows = await session.Query<AuditEvent>()
            .Where(a => a.TargetType == TenantImportRunner.AuditTarget && (a.TargetId == done.Handle || a.TargetId == failed.Handle))
            .ToListAsync(Ct);
        rows.Should().HaveCount(4, "the start's requested row, and one row per job and action, however often the run is repeated");
        rows.Count(r => r.Action == TenantImportRunner.RequestedAction).Should().Be(2);
        var completed = rows.Single(r => r.Action == TenantImportRunner.CompletedAction);
        var stopped = rows.Single(r => r.Action == TenantImportRunner.FailedAction);
        completed.TargetId.Should().Be(done.Handle);
        stopped.TargetId.Should().Be(failed.Handle);
        rows.Should().OnlyContain(r => r.TenantSlug == Tenant.DefaultSlug, "the platform's audit survives an erase of the handle");
        rows.Should().OnlyContain(r => r.ActorUserId != null);
        completed.ActorUserId.Should().Be(done.UserId);
        JsonSerializer.Serialize(rows).Should().NotContain(Marker);
        completed.Metadata.Should().ContainKeys("jobId", "file", "sources", "consistent", "enableWorkflows", "manifestSha256");
    }

    [Fact]
    public async Task A_tenant_name_with_control_characters_is_cleaned_in_the_job_and_no_log_line_holds_it()
    {
        var s = await NewAsync(tenantName: "Acme\u0007 Co\u001b[31m\nINJECTED");

        var row = await TenantOfAsync(s.Handle);

        row.Name.Should().Be("Acme Co[31mINJECTED");
        row.Name.Any(char.IsControl).Should().BeFalse();
        var lines = _logs.Where(l => l.Contains(s.Handle)).ToList();
        lines.Should().NotBeEmpty("the claim is logged");
        lines.Should().OnlyContain(l => !l.Contains('\u0007') && !l.Contains('\u001b') && !l.Contains("\nINJECTED"));
    }

    // ---------------------------------------------------------------- the tenant write

    [Fact]
    public async Task The_tenant_put_reads_the_row_again_under_the_guard_so_a_job_that_completes_before_it_is_not_written_over()
    {
        var s = await NewAsync();
        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("SuperAdmin"));
        UpdateTenantEndpoint.BeforeGuard = async () => (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);
        try
        {
            // Loaded as Suspended and queued, which the guard would refuse. The hook completes the job before the guard is taken.
            var response = await client.PutAsJsonAsync($"/api/tenants/{s.Handle}", new { name = "Renamed during the import" }, Ct);

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        }
        finally
        {
            UpdateTenantEndpoint.BeforeGuard = null;
        }

        var stored = await TenantOfAsync(s.Handle);
        stored.Name.Should().Be("Renamed during the import");
        stored.Status.Should().Be(TenantStatus.Active, "the save started from the row the job activated and not from the copy loaded before it");
    }

    // ---------------------------------------------------------------- the cost of a part

    [Fact]
    public async Task A_part_is_read_from_its_start_once_per_run_and_a_resumed_run_skips_its_prefix_once()
    {
        // One part of six rows and a chunk of two: three chunks.
        (List<SourceSpec>, List<string>) OnePart(string h)
        {
            var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid().ToString()).ToList();
            return ([new SourceSpec(typeof(UrlRedirect), [ids.Select((id, i) => RedirectLine(h, id, i)).ToList()])], ids);
        }

        var whole = await NewAsync(OnePart);
        var opened = new List<long>();
        Runner.AfterPartOpen = skipped => opened.Add(skipped);

        (await RunToEndAsync(whole)).State.Should().Be(TenantImportState.Completed);

        opened.Should().Equal([0L], "three chunks of one part in one run open the part once, so its bytes are hashed once");

        var killed = await NewAsync(OnePart);
        opened.Clear();
        Runner.AfterChunk = n => n == 2 ? throw new InvalidOperationException("killed") : Task.CompletedTask;
        var run = async () => await Runner.RunAsync(killed.Handle, killed.JobId, TimeSpan.FromMinutes(5), Ct);
        await run.Should().ThrowAsync<TenantImportRetryException>();
        Runner.AfterChunk = null;

        (await RunToEndAsync(killed)).State.Should().Be(TenantImportState.Completed);

        opened.Should().Equal([0L, 4L], "the run after the death reads the four rows before the cursor once, to hash them, and then goes on");
    }

    // ---------------------------------------------------------------- what closes a part

    [Fact]
    public async Task A_part_changed_after_the_verify_phase_fails_the_job_when_the_part_closes_and_leaves_the_handle_suspended()
    {
        var s = await NewAsync();
        await MidwayAsync(s);

        // The same length and the same manifest, one byte of the last part changed: only reading the part again shows it.
        WriteArchive(s.Handle, s.Sources, s.File, tamper: (path, data) => path.EndsWith("part-0003.ndjson", StringComparison.Ordinal)
            ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data).Replace("\"/to\"", "\"/tp\""))
            : data);
        await WriteJobAsync(s, j => j.ArchiveBytes = new FileInfo(s.Path).Length);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.Changed));
        job.Phase.Should().Be(TenantImportPhase.Write);
        (await RowsAsync<UrlRedirect>(s.Handle)).Should().Be(6, "the part that closed wrong rolled back with its chunk");
        (await TenantOfAsync(s.Handle)).Status.Should().Be(TenantStatus.Suspended);
        (await AuditAsync(s.Handle, TenantImportRunner.CompletedAction)).Should().Be(0);
        (await AuditAsync(s.Handle, TenantImportRunner.FailedAction)).Should().Be(1);
    }

    [Fact]
    public async Task A_manifest_that_states_a_part_with_the_wrong_number_of_rows_and_the_right_hash_fails_the_job_in_the_verify_phase()
    {
        // The rows of the source still add up (2 + 4 + 1), so the plan accepts it. Only reading the parts shows it.
        var s = await NewAsync(declaredRows: (path, actual) =>
            path.EndsWith("part-0001.ndjson", StringComparison.Ordinal) && actual == 3 ? 2
            : path.EndsWith("part-0002.ndjson", StringComparison.Ordinal) && actual == 3 ? 4
            : actual);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.Changed));
        job.Phase.Should().Be(TenantImportPhase.Verify);
        job.Sources.Sum(p => p.Done).Should().Be(0);
        _writer.Ids.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- the queue, after a failed run

    [Fact]
    public async Task Queueing_another_run_clears_the_count_of_failed_runs_in_the_same_save()
    {
        var s = await NewAsync();
        await WriteJobAsync(s, j => j.FailedRuns = 3);

        await Service.QueueAsync(s.Handle, s.JobId, delay: null, Ct);

        (await JobAsync(s)).FailedRuns.Should().Be(0, "the queue counts attempts of the run it holds, and this starts a new one");
        (await QueuedRunsAsync(s.Handle, s.JobId)).Should().Be(1);
    }

    [Fact]
    public async Task A_queue_write_that_meets_another_write_of_the_job_is_read_again_and_one_that_meets_a_cancel_queues_nothing()
    {
        var written = await NewAsync();
        await WriteJobAsync(written, j => j.FailedRuns = 2);
        var calls = 0;
        Service.BeforeQueueWrite = async () =>
        {
            if (++calls == 1)
            {
                await WriteJobAsync(written, j => j.Message = "written between the read and the save");
            }
        };

        await Service.QueueAsync(written.Handle, written.JobId, delay: null, Ct);

        calls.Should().Be(2, "the refused save was tried once more");
        var job = await JobAsync(written);
        job.FailedRuns.Should().Be(0);
        job.Message.Should().Be("written between the read and the save", "the other write is kept");
        (await QueuedRunsAsync(written.Handle, written.JobId)).Should().Be(1, "the refused attempt left no record behind");

        var cancelled = await NewAsync();
        await WriteJobAsync(cancelled, j => j.FailedRuns = 2);
        Service.BeforeQueueWrite = () => WriteJobAsync(cancelled, j => j.State = TenantImportState.Cancelled);

        await Service.QueueAsync(cancelled.Handle, cancelled.JobId, delay: null, Ct);

        (await JobAsync(cancelled)).State.Should().Be(TenantImportState.Cancelled);
        (await QueuedRunsAsync(cancelled.Handle, cancelled.JobId)).Should().Be(0);
    }

    // ---------------------------------------------------------------- the end of a run

    [Fact]
    public async Task A_tenant_row_that_is_gone_fails_the_job_and_is_not_retried()
    {
        var s = await NewAsync();
        await using (var session = Store.LightweightSession())
        {
            session.DeleteWhere<Tenant>(t => t.Slug == s.Handle);
            await session.SaveChangesAsync(Ct);
        }

        var more = await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);

        more.Should().BeFalse();
        var job = await JobAsync(s);
        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.TenantGone));
    }

    [Fact]
    public async Task A_cancel_or_a_changed_tenant_between_the_last_chunk_and_the_activation_leaves_the_handle_as_it_is()
    {
        var beforeLoad = await NewAsync();
        Runner.BeforeActivate = () => WriteJobAsync(beforeLoad, j => j.State = TenantImportState.Cancelled);
        (await Runner.RunAsync(beforeLoad.Handle, beforeLoad.JobId, TimeSpan.FromMinutes(5), Ct)).Should().BeFalse();
        await NothingActivatedAsync(beforeLoad, TenantImportState.Cancelled, TenantStatus.Suspended);

        // A cancel that lands after the activation was staged: the save is refused, and the job read again is Cancelled.
        var beforeSave = await NewAsync();
        Runner.BeforeActivate = null;
        Runner.BeforeActivateSave = () => WriteJobAsync(beforeSave, j => j.State = TenantImportState.Cancelled);
        (await Runner.RunAsync(beforeSave.Handle, beforeSave.JobId, TimeSpan.FromMinutes(5), Ct)).Should().BeFalse();
        await NothingActivatedAsync(beforeSave, TenantImportState.Cancelled, TenantStatus.Suspended);

        var changed = await NewAsync();
        Runner.BeforeActivateSave = null;
        Runner.BeforeActivate = () => ChangeTenantAsync(changed, t => t.Status = TenantStatus.Active);
        (await Runner.RunAsync(changed.Handle, changed.JobId, TimeSpan.FromMinutes(5), Ct)).Should().BeFalse();
        await NothingActivatedAsync(changed, TenantImportState.Failed, TenantStatus.Active);
        (await JobAsync(changed)).Message.Should().Be(Fixed(TenantImportMessages.TenantChanged));
    }

    private async Task NothingActivatedAsync(Scenario s, TenantImportState state, TenantStatus tenant)
    {
        (await JobAsync(s)).State.Should().Be(state);
        (await TenantOfAsync(s.Handle)).Status.Should().Be(tenant);
        (await AuditAsync(s.Handle, TenantImportRunner.CompletedAction)).Should().Be(0);
        await using var session = Store.QuerySession();
        (await session.Query<Membership>().CountAsync(m => m.TenantSlug == s.Handle, Ct)).Should().Be(0, "nobody is made administrator of a handle that did not go live");
    }

    [Fact]
    public async Task A_write_to_the_job_during_the_activation_is_read_again_once_and_then_fails_with_a_fixed_sentence()
    {
        var once = await NewAsync();
        var calls = 0;
        Runner.BeforeActivateSave = async () =>
        {
            if (++calls == 1)
            {
                await WriteJobAsync(once, j => j.Message = "written during the activation");
            }
        };

        (await RunToEndAsync(once)).State.Should().Be(TenantImportState.Completed);
        (await TenantOfAsync(once.Handle)).Status.Should().Be(TenantStatus.Active);
        (await AuditAsync(once.Handle, TenantImportRunner.CompletedAction)).Should().Be(1);

        var always = await NewAsync();
        Runner.BeforeActivateSave = () => WriteJobAsync(always, j => j.Message = $"written {Guid.NewGuid()}");

        var job = await RunToEndAsync(always);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.Conflict));
        await using var session = Store.QuerySession();
        (await session.Query<Membership>().CountAsync(m => m.TenantSlug == always.Handle, Ct)).Should().Be(0);
        (await TenantOfAsync(always.Handle)).Status.Should().Be(TenantStatus.Suspended);
    }

    [Fact]
    public async Task A_finished_import_whose_activation_failed_is_activated_by_the_next_run_although_the_file_is_gone()
    {
        var s = await NewAsync();
        Runner.BeforeActivate = () => throw new InvalidOperationException("dies at the activation");
        var run = async () => await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);
        await run.Should().ThrowAsync<TenantImportRetryException>();
        Runner.BeforeActivate = null;
        (await JobAsync(s)).Phase.Should().Be(TenantImportPhase.Activate);
        File.Delete(s.Path);
        _writer.Available = false;

        var more = await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);

        more.Should().BeFalse();
        (await JobAsync(s)).State.Should().Be(TenantImportState.Completed, "the activation reads nothing from the archive");
        (await TenantOfAsync(s.Handle)).Status.Should().Be(TenantStatus.Active);
    }

    [Fact]
    public async Task A_requester_who_was_removed_from_the_handle_comes_back_as_its_only_administrator()
    {
        var s = await NewAsync();
        var otherRole = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            session.Store(new Membership
            {
                Id = Guid.NewGuid(), UserId = s.UserId, TenantSlug = s.Handle, Status = MembershipStatus.Removed, RoleIds = [otherRole],
            });
            await session.SaveChangesAsync(Ct);
        }

        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);

        await using var read = Store.QuerySession();
        var members = await read.Query<Membership>().Where(m => m.TenantSlug == s.Handle).ToListAsync(Ct);
        members.Should().ContainSingle();
        members[0].Status.Should().Be(MembershipStatus.Active);
        members[0].RoleIds.Should().Equal(SystemRoles.AdminRoleId);
    }

    [Fact]
    public async Task A_write_that_meets_the_lock_of_a_running_import_is_told_about_the_import_and_not_about_an_erase()
    {
        var s = await NewAsync();
        await using var held = await TenantWriteGuard.TakeForImportAsync(Store, s.Handle, Ct);
        held.Refusal.Should().BeNull();

        await using var writer = await TenantWriteGuard.TakeAsync(Store, s.Handle, Ct);

        writer.Refusal.Should().NotBeNull();
        writer.Refusal!.Status.Should().Be(409);
        writer.Refusal.Message.Should().Be(TenantImportJobs.ActiveMessage);
    }

    // ---------------------------------------------------------------- doubles

    private sealed class TestWriter : ITenantImportWriter
    {
        private readonly Lock _gate = new();
        private IDocumentOperations? _last;

        public bool Available { get; set; } = true;

        /// <summary>The ids of the lines handed over, in order, a line handed over twice twice.</summary>
        public List<string> Ids { get; } = [];

        /// <summary>The number of lines handed over in each session, which is each chunk.</summary>
        public List<int> ChunkSizes { get; } = [];

        public Func<TenantImportLine, Exception?>? Throw { get; set; }

        public ValueTask<TenantImportLineResult> WriteAsync(TenantImportLine line, CancellationToken ct)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_last, line.Session))
                {
                    _last = line.Session;
                    ChunkSizes.Add(0);
                }

                ChunkSizes[^1]++;
                using var json = JsonDocument.Parse(line.Json);
                Ids.Add(json.RootElement.GetProperty("Id").GetString()!);
            }

            if (Throw?.Invoke(line) is { } failure)
            {
                throw failure;
            }

            // Insert, never Store: a replayed chunk is refused by the table.
            var row = JsonSerializer.Deserialize(line.Json.Span, line.Source.DocumentType!, RowJson)!;
            line.Session.InsertObjects([row]);
            return ValueTask.FromResult(TenantImportLineResult.Written);
        }
    }

    private sealed class CapturingSink(ConcurrentQueue<string> lines) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => lines.Enqueue($"{logEvent.RenderMessage()} {logEvent.Exception}");
    }
}
