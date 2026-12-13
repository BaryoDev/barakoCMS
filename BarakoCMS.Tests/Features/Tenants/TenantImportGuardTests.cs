using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using barakoCMS.Data;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// Every route that reads a tenant import job and refuses because of it (#897). The jobs are stored directly in the
/// handle's partition, since nothing here can start an import: the refusals are what the later passes lean on.
/// </summary>
[Collection("Integration1")]
public class TenantImportGuardTests : IAsyncLifetime
{
    private const string ActiveSentence = "An import of this tenant is queued or running";
    private const string NotCompletedSentence = "has not completed";

    private static readonly string ExportDirectory = Path.Combine(Path.GetTempPath(), "barako-import-guard-exports");

    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];

    public TenantImportGuardTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    private TenantDocumentWalker Walker => _fixture.Services.GetRequiredService<TenantDocumentWalker>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var slug in _slugs)
        {
            await using (var partition = Store.LightweightSession(slug))
            {
                partition.DeleteWhere<TenantImportJob>(x => x.Id != Guid.Empty);
                partition.DeleteWhere<TenantExportJob>(x => x.Id != Guid.Empty);
                await partition.SaveChangesAsync();
            }

            await using var shared = Store.LightweightSession();
            shared.DeleteWhere<Tenant>(x => x.Slug == slug);
            shared.DeleteWhere<AuditEvent>(x => x.TenantSlug == slug || (x.Action == TenantEraser.AuditAction && x.TargetId == slug));
            await shared.SaveChangesAsync();
        }

        if (Directory.Exists(ExportDirectory))
        {
            Directory.Delete(ExportDirectory, recursive: true);
        }
    }

    private async Task<string> TenantAsync(TenantStatus status = TenantStatus.Suspended)
    {
        var slug = TestNames.Slug("ig");
        _slugs.Add(slug);
        await using var shared = Store.LightweightSession();
        shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, Status = status });
        await shared.SaveChangesAsync(Ct);
        return slug;
    }

    private async Task<Guid> JobAsync(string slug, TenantImportState state, DateTimeOffset? created = null)
    {
        var job = new TenantImportJob
        {
            Id = Guid.NewGuid(),
            RequestedBy = Guid.NewGuid(),
            File = "guard.tenant-export.zip",
            ManifestSha256 = new string('a', 64),
            State = state,
            CreatedAt = created ?? DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await using var session = Store.LightweightSession(slug);
        session.Store(job);
        await session.SaveChangesAsync(Ct);
        return job.Id;
    }

    private async Task SetStateAsync(string slug, Guid id, TenantImportState state)
    {
        await using var session = Store.LightweightSession(slug);
        var job = (await session.LoadAsync<TenantImportJob>(id, Ct))!;
        job.State = state;
        session.Store(job);
        await session.SaveChangesAsync(Ct);
    }

    private Task<HttpClient> PlatformAsync() => _fixture.CreateClientAsync("SuperAdmin");

    private async Task<Tenant> StoredAsync(string slug) => await TenantProfileSeed.StoredAsync(_fixture, slug, Ct);

    private static async Task<string> BodyAsync(HttpResponseMessage response) => await response.Content.ReadAsStringAsync(Ct);

    private Task<HttpResponseMessage> EraseAsync(HttpClient client, string slug) =>
        client.PostAsJsonAsync($"/api/tenants/{slug}/erase", new { confirm = slug }, Ct);

    private async Task<long> JobRowsAsync(string slug) =>
        (await Walker.CountAsync(slug, Ct)).Counts.Single(c => c.Name == typeof(TenantImportJob).FullName).Rows;

    // ---------------------------------------------------------------- erase

    [Fact]
    public async Task The_erase_is_refused_while_an_import_is_queued_or_running_and_removes_a_failed_jobs_record_afterwards()
    {
        var slug = await TenantAsync();
        var id = await JobAsync(slug, TenantImportState.Queued);
        var client = await PlatformAsync();
        (await JobRowsAsync(slug)).Should().Be(1, "the erase counts the job, so it removes it");

        foreach (var state in new[] { TenantImportState.Queued, TenantImportState.Running })
        {
            await SetStateAsync(slug, id, state);

            var refused = await EraseAsync(client, slug);

            refused.StatusCode.Should().Be(HttpStatusCode.Conflict, state.ToString());
            (await BodyAsync(refused)).Should().Contain(ActiveSentence);
            (await StoredAsync(slug)).Erasure.Should().BeNull($"a refused erase does not start, with the job {state}");
            (await JobRowsAsync(slug)).Should().Be(1);
        }

        await SetStateAsync(slug, id, TenantImportState.Failed);

        var erased = await EraseAsync(client, slug);

        erased.StatusCode.Should().Be(HttpStatusCode.OK, await BodyAsync(erased));
        (await StoredAsync(slug)).Status.Should().Be(TenantStatus.Erased);
        (await TenantImportJobs.NewestAsync(Store, slug, Ct)).Should().BeNull("the record of a failed import goes with the rest of the handle");
        (await JobRowsAsync(slug)).Should().Be(0);
    }

    // ---------------------------------------------------------------- the write guard

    [Fact]
    public async Task Tenant_put_email_put_and_site_mode_put_are_refused_while_an_import_is_queued_or_running()
    {
        var slug = await TenantAsync();
        var id = await JobAsync(slug, TenantImportState.Queued);
        var client = await PlatformAsync();
        var writes = new (string Route, object Body)[]
        {
            ($"/api/tenants/{slug}", new { name = "Renamed by a put" }),
            ($"/api/tenants/{slug}/email", new { fromAddress = "hello@example.com" }),
            ($"/api/tenants/{slug}/site-mode", new { mode = "Holding" }),
        };

        foreach (var state in new[] { TenantImportState.Queued, TenantImportState.Running })
        {
            await SetStateAsync(slug, id, state);
            foreach (var (route, body) in writes)
            {
                var response = await client.PutAsJsonAsync(route, body, Ct);

                response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{route} with the job {state}: {await BodyAsync(response)}");
                (await BodyAsync(response)).Should().Contain(ActiveSentence, route);
            }
        }

        (await StoredAsync(slug)).Name.Should().Be(slug, "a refused write changes nothing");

        // A job that is over lets the same write through, so the refusal above is the job and not the route.
        await SetStateAsync(slug, id, TenantImportState.Failed);
        var allowed = await client.PutAsJsonAsync($"/api/tenants/{slug}", writes[0].Body, Ct);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, await BodyAsync(allowed));
        (await StoredAsync(slug)).Name.Should().Be("Renamed by a put");
    }

    // ---------------------------------------------------------------- the exports

    [Fact]
    public async Task Both_export_routes_are_409_for_a_handle_with_a_failed_cancelled_or_running_import_and_work_for_a_completed_one()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { ["Tenants:Export:Directory"] = ExportDirectory });
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("SuperAdmin"));
        var slug = await TenantAsync();
        var id = await JobAsync(slug, TenantImportState.Failed);

        foreach (var state in new[] { TenantImportState.Failed, TenantImportState.Cancelled, TenantImportState.Running })
        {
            await SetStateAsync(slug, id, state);

            var legacy = await client.GetAsync($"/api/tenants/{slug}/export", Ct);
            var start = await client.PostAsJsonAsync($"/api/tenants/{slug}/exports", new { }, Ct);

            legacy.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{state}: {await BodyAsync(legacy)}");
            (await BodyAsync(legacy)).Should().Contain(NotCompletedSentence, state.ToString());
            start.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{state}: {await BodyAsync(start)}");
            (await BodyAsync(start)).Should().Contain(NotCompletedSentence, state.ToString());
        }

        await SetStateAsync(slug, id, TenantImportState.Completed);

        var served = await client.GetAsync($"/api/tenants/{slug}/export", Ct);
        served.StatusCode.Should().Be(HttpStatusCode.OK, "a completed import is a tenant like any other: " + await BodyAsync(served));

        var exports = host.Services.GetRequiredService<TenantExportService>();
        exports.EnqueueRuns = false;
        var started = await exports.StartAsync(slug, false, Guid.NewGuid(), "import-guard", Ct);
        started.Kind.Should().Be(TenantExportKind.Ok, started.Message);
    }

    // ---------------------------------------------------------------- the switch to Active

    [Fact]
    public async Task A_put_to_active_is_409_for_a_handle_with_a_failed_or_cancelled_import_and_works_after_the_erase()
    {
        var slug = await TenantAsync();
        var id = await JobAsync(slug, TenantImportState.Failed);
        var client = await PlatformAsync();
        var activate = new { name = slug, status = "Active" };

        foreach (var state in new[] { TenantImportState.Failed, TenantImportState.Cancelled })
        {
            await SetStateAsync(slug, id, state);

            var refused = await client.PutAsJsonAsync($"/api/tenants/{slug}", activate, Ct);

            refused.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{state}: {await BodyAsync(refused)}");
            (await BodyAsync(refused)).Should().Contain(NotCompletedSentence);
            (await StoredAsync(slug)).Status.Should().Be(TenantStatus.Suspended, $"a handle with a {state} import is not switched on");
        }

        // A completed import is a tenant like any other, and switching it off is never refused.
        await SetStateAsync(slug, id, TenantImportState.Completed);
        (await client.PutAsJsonAsync($"/api/tenants/{slug}", activate, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsJsonAsync($"/api/tenants/{slug}", new { name = slug, status = "Suspended" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        await SetStateAsync(slug, id, TenantImportState.Failed);
        (await EraseAsync(client, slug)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await TenantImportJobs.NewestAsync(Store, slug, Ct)).Should().BeNull();

        // The handle is made again the way a create does it, over the tombstone's row.
        await using (var again = Store.LightweightSession())
        {
            var row = await StoredAsync(slug);
            row.Status = TenantStatus.Suspended;
            row.Erasure = null;
            row.Name = slug;
            again.Store(row);
            await again.SaveChangesAsync(Ct);
        }

        var works = await client.PutAsJsonAsync($"/api/tenants/{slug}", activate, Ct);
        works.StatusCode.Should().Be(HttpStatusCode.OK, await BodyAsync(works));
        (await StoredAsync(slug)).Status.Should().Be(TenantStatus.Active);
    }

    // ---------------------------------------------------------------- the seed file

    private sealed class HostShim(IServiceProvider services) : IHost
    {
        public IServiceProvider Services { get; } = services;

        public void Dispose() { }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_seed_that_declares_a_handle_with_a_running_or_failed_import_leaves_the_row_alone()
    {
        var running = await TenantAsync();
        var failed = await TenantAsync();
        var completed = await TenantAsync();
        await JobAsync(running, TenantImportState.Running);
        await JobAsync(failed, TenantImportState.Failed);
        await JobAsync(completed, TenantImportState.Completed);
        var tenants = new[] { running, failed, completed }.ToDictionary(s => s, _ => (object)new { name = "From the file", isActive = true });
        var path = Path.Combine(Path.GetTempPath(), $"seed-{Guid.NewGuid():n}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { version = 1, tenants }), Ct);

        try
        {
            await DataSeeder.SeedAsync(new HostShim(_fixture.WithSettings(new Dictionary<string, string?>
            {
                ["Seed:File"] = path,
                ["Seed:DemoContent"] = "false",
            }).Services));
        }
        finally
        {
            File.Delete(path);
        }

        foreach (var slug in new[] { running, failed })
        {
            var left = await StoredAsync(slug);
            left.Status.Should().Be(TenantStatus.Suspended, "the file does not switch a half imported handle on");
            left.Name.Should().Be(slug, "the file does not rename it either");
        }

        var control = await StoredAsync(completed);
        control.Status.Should().Be(TenantStatus.Active, "a handle whose import completed is the file's like any other");
        control.Name.Should().Be("From the file");
    }

    // ---------------------------------------------------------------- the create

    [Fact]
    public async Task Post_tenants_takes_the_erase_lock_before_it_reads_the_tombstone()
    {
        var slug = TestNames.Slug("ig");
        _slugs.Add(slug);
        var client = await PlatformAsync();

        await using (var held = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(slug), Ct))
        {
            held.Should().NotBeNull();

            var response = await client.PostAsJsonAsync("/api/tenants", new { handle = slug, name = "Held" }, Ct);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyAsync(response));
            (await BodyAsync(response)).Should().Contain("in use");
            await using var query = Store.QuerySession();
            (await query.Query<Tenant>().CountAsync(t => t.Slug == slug, Ct)).Should().Be(0, "a refused create writes nothing");
        }
    }

    [Fact]
    public async Task Post_tenants_for_a_handle_that_exists_or_is_being_erased_is_the_400_it_was_even_while_the_lock_is_held()
    {
        var existing = await TenantAsync();
        var erasing = await TenantAsync(TenantStatus.Suspended);
        await using (var edit = Store.LightweightSession())
        {
            var row = await StoredAsync(erasing);
            row.Erasure = new TenantErasure { StartedBy = Guid.NewGuid() };
            edit.Store(row);
            await edit.SaveChangesAsync(Ct);
        }

        var client = await PlatformAsync();
        await using (var heldExisting = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(existing), Ct))
        await using (var heldErasing = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(erasing), Ct))
        {
            var exists = await client.PostAsJsonAsync("/api/tenants", new { handle = existing, name = "Again" }, Ct);
            var beingErased = await client.PostAsJsonAsync("/api/tenants", new { handle = erasing, name = "Again" }, Ct);

            exists.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyAsync(exists));
            (await BodyAsync(exists)).Should().Contain("already exists");
            beingErased.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyAsync(beingErased));
            (await BodyAsync(beingErased)).Should().Contain("is being erased");
        }
    }

    [Fact]
    public async Task Post_tenants_for_an_erased_handle_under_a_held_lock_is_409_and_leaves_the_tombstone_as_it_was()
    {
        var slug = await TenantAsync(TenantStatus.Erased);
        await using (var edit = Store.LightweightSession())
        {
            var row = await StoredAsync(slug);
            row.Erasure = new TenantErasure { StartedBy = Guid.NewGuid(), CompletedAt = DateTime.UtcNow };
            edit.Store(row);
            await edit.SaveChangesAsync(Ct);
        }

        var before = await StoredAsync(slug);
        var client = await PlatformAsync();
        await using (var held = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(slug), Ct))
        {
            var response = await client.PostAsJsonAsync("/api/tenants", new { handle = slug, name = "Reborn" }, Ct);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyAsync(response));
        }

        var after = await StoredAsync(slug);
        after.Id.Should().Be(before.Id);
        after.Status.Should().Be(TenantStatus.Erased);
        after.Name.Should().Be(before.Name);
    }

    // ---------------------------------------------------------------- the runner's guard, and which job decides

    [Fact]
    public async Task The_guard_the_runner_takes_is_not_refused_by_its_own_job_and_still_refuses_an_erase_and_a_missing_tenant()
    {
        var slug = await TenantAsync();
        await JobAsync(slug, TenantImportState.Running);

        await using (var runner = await TenantWriteGuard.TakeForImportAsync(Store, slug, Ct))
        {
            runner.Refusal.Should().BeNull("the runner is the import, so its own job does not stop it");
        }

        await using (var other = await TenantWriteGuard.TakeAsync(Store, slug, Ct))
        {
            other.Refusal.Should().NotBeNull("every other writer is refused while the job runs");
            other.Refusal!.Status.Should().Be(409);
            other.Refusal.Message.Should().Contain(ActiveSentence);
        }

        await using (var missing = await TenantWriteGuard.TakeForImportAsync(Store, TestNames.Slug("nobody"), Ct))
        {
            missing.Refusal.Should().NotBeNull();
            missing.Refusal!.Status.Should().Be(404, "a tenant that is gone is gone for the runner too");
        }

        await using (var edit = Store.LightweightSession())
        {
            var row = await StoredAsync(slug);
            row.Erasure = new TenantErasure { StartedBy = Guid.NewGuid() };
            edit.Store(row);
            await edit.SaveChangesAsync(Ct);
        }

        await using var erasing = await TenantWriteGuard.TakeForImportAsync(Store, slug, Ct);
        erasing.Refusal.Should().NotBeNull();
        erasing.Refusal!.Status.Should().Be(409, "an erase that has started stops the runner, which then fails the job");
    }

    [Fact]
    public async Task The_newest_job_of_the_handle_decides_and_a_job_of_another_handle_is_not_seen()
    {
        var now = DateTimeOffset.UtcNow;
        var healed = await TenantAsync();
        await JobAsync(healed, TenantImportState.Failed, now.AddHours(-2));
        var newer = await JobAsync(healed, TenantImportState.Completed, now.AddHours(-1));
        var broken = await TenantAsync();
        await JobAsync(broken, TenantImportState.Completed, now.AddHours(-2));
        await JobAsync(broken, TenantImportState.Failed, now.AddHours(-1));
        var other = await TenantAsync();
        await JobAsync(other, TenantImportState.Queued);
        var none = await TenantAsync();

        (await TenantImportJobs.NewestAsync(Store, healed, Ct))!.Id.Should().Be(newer);
        (await TenantImportJobs.BlocksServingAsync(Store, healed, Ct)).Should().BeFalse("an older failed job does not outvote a newer completed one");
        (await TenantImportJobs.BlocksServingAsync(Store, broken, Ct)).Should().BeTrue("the newest job is the one that failed");
        (await TenantImportJobs.ActiveAsync(Store, healed, Ct)).Should().BeFalse();
        (await TenantImportJobs.ActiveAsync(Store, other, Ct)).Should().BeTrue();

        (await TenantImportJobs.NewestAsync(Store, none, Ct)).Should().BeNull("a handle that never had a job has none, whatever another handle holds");
        (await TenantImportJobs.BlocksServingAsync(Store, none, Ct)).Should().BeFalse();
        (await TenantImportJobs.ActiveAsync(Store, none, Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task A_job_stored_from_a_stale_load_is_refused_so_a_cancel_is_never_written_over()
    {
        var slug = await TenantAsync();
        var id = await JobAsync(slug, TenantImportState.Running);
        await using var runner = Store.LightweightSession(slug);
        var loaded = (await runner.LoadAsync<TenantImportJob>(id, Ct))!;

        await SetStateAsync(slug, id, TenantImportState.Cancelled);
        loaded.State = TenantImportState.Completed;
        runner.Store(loaded);
        var save = async () => await runner.SaveChangesAsync(Ct);

        await save.Should().ThrowAsync<JasperFx.ConcurrencyException>("the session remembers the version it loaded");
        (await TenantImportJobs.NewestAsync(Store, slug, Ct))!.State.Should().Be(TenantImportState.Cancelled);
    }

    // ---------------------------------------------------------------- every writer of Active

    /// <summary>
    /// The lines of the host's own source that write a tenant's status, each with the reason it is safe. A new writer is a
    /// decision: it fails here until it is named, and it has to refuse a handle whose import did not complete, or say why it cannot.
    /// </summary>
    private static readonly Dictionary<string, string> Writers = new()
    {
        ["barakoCMS/Features/Tenants/Imports/TenantImportRunner.Activate.cs|tenant.Status = TenantStatus.Active;"] =
            "the import runner switching the handle on when its own job finished every row, under the erase lock and only for the row the job claimed",
        ["barakoCMS/Features/Tenants/Imports/TenantImportService.cs|Status = TenantStatus.Suspended,"] =
            "the claim of a handle for an import makes the row Suspended, and only the runner above switches it on",
        ["barakoCMS/Features/Tenants/Endpoints.cs|true => TenantStatus.Active,"] =
            "the status a PUT or a POST asks for. A PUT switching to Active asks TenantImportJobs.BlocksServingAsync first",
        ["barakoCMS/Features/Tenants/Endpoints.cs|tenant.Status = status;"] =
            "the PUT saving the status it asked for, after the refusal above it",
        ["barakoCMS/Features/Tenants/Endpoints.cs|Status = TenantWriteRequestValidator.Requested(req, TenantStatus.Active),"] =
            "POST /api/tenants makes a new row, or reuses a tombstone's, under the erase lock. The erase removed the tombstone's jobs",
        ["barakoCMS/Features/Tenants/Import/Endpoint.cs|tenant.Status = TenantStatus.Active;"] =
            "the bundle import claims a handle that is free or erased, under the erase lock, so no job of the handle exists",
        ["barakoCMS/Data/SeedFile.cs|var status = declared.IsActive ? TenantStatus.Active"] =
            "the seed file, which leaves a handle alone whose newest import did not complete",
        ["barakoCMS/Data/SeedFile.cs|tenant.Status = status;"] =
            "the seed file saving the status above, after the same refusal",
        ["barakoCMS/Features/Tenants/Erase/TenantEraser.cs|tenant.Status = TenantStatus.Suspended;"] =
            "the erase switching the tenant off, which is never a switch to Active",
        ["barakoCMS/Features/Tenants/Erase/TenantEraser.cs|tenant.Status = TenantStatus.Erased;"] =
            "the erase writing its tombstone, which is never a switch to Active",
        ["BarakoCMS.Abstractions/Models/Tenant.cs|public TenantStatus Status { get; set; } = TenantStatus.Active;"] =
            "the default of a new row, which no job can belong to yet",
        ["BarakoCMS.Abstractions/Models/Tenant.cs|Status = TenantStatus.Suspended;"] =
            "the stored IsActive flag of an old row read as Suspended, never as Active",
        ["barakoCMS/Features/Tenants/Import/Endpoint.cs|Status = TenantStatus.Suspended,"] =
            "the bundle import makes a new row Suspended, and switches it on only in the line listed for that file",
        ["barakoCMS/Features/Tenants/VerifyDomainEndpoint.cs|Status = row.Status,"] =
            "a domain claim's status copied into a response, not a tenant's",
        ["barakoCMS/Features/Tenants/VerifyDomainEndpoint.cs|response.Status = current.Status;"] =
            "a domain claim's status copied into a response, not a tenant's",
        ["barakoCMS/Features/Tenants/TenantResponse.cs|Status = t.Status,"] =
            "the response copies the tenant's status out and does not store it",
        ["barakoCMS/Features/Tenants/TenantResponse.cs|Status = row.Status,"] =
            "the response copies the tenant's status out and does not store it",
        ["barakoCMS/Features/Tenants/Imports/TenantImportPlanner.cs|Tenant = new PlanTenant { Handle = Clean(m.TenantHandle), Name = Clean(m.TenantName), Status = Clean(m.TenantStatus) },"] =
            "the plan shows the status the archive holds as text and writes no row",
        ["barakoCMS/Infrastructure/Sync/CollectionSyncService.cs|span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);"] =
            "a trace span status, not a tenant's",
        ["BarakoCMS.Testing/BarakoTestHost.cs|Status = MembershipStatus.Active,"] =
            "a membership made for the test host, not a tenant status",
        ["BarakoCMS.Testing/BarakoTestHost.cs|session.Store(new Tenant { Id = Guid.NewGuid(), Slug = value, Name = value, Status = TenantStatus.Active });"] =
            "the test host making a tenant of its own, where no import exists",
    };

    private static readonly Regex ReadsActive = new(
        @"(==|!=)\s*(barakoCMS\.Models\.)?TenantStatus\.Active|TenantStatus\.Active\s*(==|!=)|\bis\s+(not\s+)?(\{[^}]*)?TenantStatus\.Active|Status:\s*(not\s+)?TenantStatus\.Active",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // Any assignment to a member called Status, an object initialiser line, a Marten patch or a SetStatus call, in a file
    // that names TenantStatus. A value of that type cannot get into a tenant from a file that never names it, so this
    // finds row.Status = parsed and the like, whatever the variable is called, and over-lists rather than miss.
    private static readonly Regex AssignsStatus = new(
        @"(?<![=!<>])\bStatus\s*=[^=>]|\bPatch\b.*\bStatus\b|\bStatus\b.*\bPatch\b|\bSetStatus\b",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex NamesTenantStatus = new(@"\bTenantStatus\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "barakoCMS.sln")))
        {
            directory = directory.Parent;
        }

        directory.Should().NotBeNull("the test binary sits under the repository");
        return directory!.FullName;
    }

    /// <summary>
    /// Every line, in a file that names TenantStatus, that assigns a Status or names Active other than to compare with it.
    /// It lists lines that write a status of anything, a tenant's or a DTO's, and each one carries its reason.
    /// </summary>
    private static SortedSet<string> WritersFound()
    {
        var root = RepositoryRoot();
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var projects = Directory.GetDirectories(root)
            .Where(d => Path.GetFileName(d) is { } n && (n == "barakoCMS" || (n.StartsWith("BarakoCMS.", StringComparison.Ordinal) && n != "BarakoCMS.Tests")));
        foreach (var project in projects)
        {
            foreach (var file in Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal))
                {
                    continue;
                }

                var lines = File.ReadAllLines(file);
                if (!lines.Any(l => NamesTenantStatus.IsMatch(l)))
                {
                    continue;
                }

                foreach (var line in lines)
                {
                    var text = line.Trim();
                    if (text.StartsWith("//", StringComparison.Ordinal) || text.StartsWith('*'))
                    {
                        continue;
                    }

                    var names = text.Contains("TenantStatus.Active", StringComparison.Ordinal) && !ReadsActive.IsMatch(text);
                    if (names || AssignsStatus.IsMatch(text))
                    {
                        found.Add($"{relative}|{text}");
                    }
                }
            }
        }

        return found;
    }

    [Fact]
    public void Every_writer_of_tenant_status_to_Active_is_covered()
    {
        var found = WritersFound();

        found.Should().NotBeEmpty("a scan that finds nothing reads the wrong folders");
        Writers.Values.Should().OnlyContain(reason => reason.Length > 20, "each writer is named with its reason");
        found.Should().BeEquivalentTo(Writers.Keys,
            "a line that writes a tenant's status is either in this list with its reason or it is new. A new one has to refuse a handle "
            + "whose newest import did not complete (TenantImportJobs.BlocksServingAsync), or say here why it cannot meet one");
    }
}
