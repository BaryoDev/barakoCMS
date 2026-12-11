using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Decisions;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Probe = BarakoCMS.Tests.TokenFieldProbe;
using R = BarakoCMS.Tests.RollupProbe;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// An EntryField wait is resumed by the projection daemon from the event a write raised, and not by a
/// test handing the event over. Each case parks a run on the entry, makes the write through the real
/// route or job, waits for the daemon's workflow shard to pass the write, and reads the run.
/// </summary>
/// <remarks>
/// <para>
/// Not driven here: a field removal, since a removed field is not a change and no wait can be met by
/// it, which <c>WorkflowFieldWaitTests</c> pins. A collection sync runs on the derived host of
/// <c>CollectionSyncTests</c>, whose outbound source is stubbed, and a site settings apply in a tenant
/// of its own.
/// </para>
/// <para>
/// A run is seeded as parked, on a wait written for the state the write leaves, so that the signal is
/// the only thing that can end it while the hosted runner is stopped.
/// </para>
/// </remarks>
[Collection("IntegrationSerial")]
public class WorkflowFieldWaitDispatchTests : IAsyncDisposable
{
    private readonly IntegrationTestFixture _fixture;
    private readonly WorkflowStopHarness _harness;

    public WorkflowFieldWaitDispatchTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _harness = new WorkflowStopHarness(fixture);

        // The job a field change queues runs on a queue a disposed host may still own, as in ChangeFieldTests.
        FastEndpointsResolver.ClaimJobQueues(fixture.Services);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A run left Pending or Running is claimed by whichever runner looks next, so each test takes its runs away.
    public async ValueTask DisposeAsync() => await _harness.RemoveSeededAsync();

    [Fact]
    public async Task An_edit_through_the_update_route_resumes_the_wait()
    {
        var type = await StoreTypeAsync(R.Plain("Stage", "string"));
        var entry = await CreateAsync(type, new() { ["Stage"] = "New" });
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, "Stage=Paid", baseline: null);

            var update = await Probe.UpdateAsync(_fixture, await Probe.AdminAsync(_fixture), entry, new() { ["Stage"] = "Paid" });
            update.StatusCode.Should().Be(HttpStatusCode.OK, await update.Content.ReadAsStringAsync(Ct));

            (await ResumedAfterDispatchAsync(run)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    /// <summary>The wait names the field as it is called after the job, so it is met when the job has moved the value.</summary>
    [Fact]
    public async Task A_rename_job_resumes_the_wait()
    {
        var type = await StoreTypeAsync(R.Plain("Doctor", "string"));
        var entry = await CreateAsync(type, new() { ["Doctor"] = "Dr 0" });
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, "Practitioner=Dr 0", baseline: null);
            (await ResumedByAsync(run)).Should().BeNull("the field is not called that yet");

            await ChangeFieldAsync(type, "Doctor", new { newName = "Practitioner" });

            (await ResumedAfterDispatchAsync(run)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    /// <summary>A string "02" is not "2", and the integer the convert job writes is.</summary>
    [Fact]
    public async Task A_convert_job_resumes_the_wait()
    {
        var type = await StoreTypeAsync(R.Plain("Qty", "string"));
        var entry = await CreateAsync(type, new() { ["Qty"] = "02" });
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, "Qty=2", baseline: null);
            (await ResumedByAsync(run)).Should().BeNull("a string '02' is not '2'");

            await ChangeFieldAsync(type, "Qty", new { toType = "int" });

            (await ResumedAfterDispatchAsync(run)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    /// <summary>The recount the rollup drain makes after a line is written changes the header's total.</summary>
    [Fact]
    public async Task A_rollup_recount_resumes_a_wait_for_the_total_to_change()
    {
        var pair = await R.StorePairAsync(_fixture);
        var admin = await Probe.AdminAsync(_fixture);
        var header = await R.HeaderAsync(_fixture, admin, pair);
        await R.DrainAsync(_fixture);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var baseline = await FingerprintOfAsync(pair.Header, header, "Total");
            run = await ParkAsync(header, pair.Header, "Total", baseline);
            (await ResumedByAsync(run)).Should().BeNull();

            await R.LineAsync(_fixture, admin, pair, header, 5);
            await R.DrainAsync(_fixture);

            (await ResumedAfterDispatchAsync(run)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    /// <summary>A decision task's answer is written to its entry by the workflow, with no request behind it.</summary>
    [Fact]
    public async Task A_decision_task_changing_state_resumes_the_wait()
    {
        var type = await StoreTypeAsync(R.Plain(DecisionTasks.StateField, "string"));
        var entry = await CreateAsync(type, new() { [DecisionTasks.StateField] = DecisionTasks.Open });
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, $"{DecisionTasks.StateField}={DecisionTasks.Answered}", baseline: null);

            using (var scope = _fixture.Services.CreateScope())
            {
                var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
                var task = (await session.LoadAsync<Content>(entry, Ct))!;
                var marked = await DecisionTasks.MarkAsync(
                    scope.ServiceProvider.GetRequiredService<IContentWriter>(), session, NullLogger.Instance, task,
                    DecisionTasks.Answered, Guid.NewGuid(), "yes", null, Ct);
                marked.Should().BeTrue();
            }

            (await ResumedAfterDispatchAsync(run)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    /// <summary>A sync that brings a new value for an entry it made before writes it with an event the daemon routes.</summary>
    [Fact]
    public async Task A_collection_sync_resumes_the_wait()
    {
        var syncs = new BarakoCMS.Tests.Features.Collections.CollectionSyncTests(_fixture);
        var downloads = 1200;
        var setup = await syncs.ArrangeAsync(() => (HttpStatusCode.OK, Packages(downloads)));
        (await syncs.RunAsync(setup)).GetProperty("created").GetInt32().Should().Be(1);
        var entry = (await syncs.EntriesAsync(setup.Type)).Single().Id;
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, setup.Type, "downloads=1500", baseline: null);
            (await ResumedByAsync(run)).Should().BeNull();

            downloads = 1500;
            (await syncs.RunAsync(setup)).GetProperty("updated").GetInt32().Should().Be(1);

            (await ResumedAfterDispatchAsync(run)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    /// <summary>A site settings apply writes the tenant's site entry with an event the daemon routes, in that tenant.</summary>
    [Fact]
    public async Task A_site_settings_apply_resumes_the_wait()
    {
        var callers = new BarakoCMS.Tests.Features.Config.ConfigCallers(_fixture);
        var tenant = await callers.TenantAsync();
        var site = BarakoCMS.Tests.Features.Config.ConfigCallers.Type("site", ("Name", "string"), ("Tagline", "string"));
        site.IsSingleton = true;
        await callers.StoreInTenantAsync(tenant, site);
        var client = await callers.SuperAdminAsync(tenant);
        (await client.PostAsJsonAsync("/api/contents", new { contentType = "site", status = "Published", data = new Dictionary<string, object> { ["Name"] = "Shop", ["Tagline"] = "Before" } }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var entry = (await callers.InTenantAsync(tenant, s => s.Query<Content>().SingleAsync(c => c.ContentType == "site", Ct)))!.Id;
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, "site", "Tagline=After", baseline: null, tenant);

            var (applied, body) = await BarakoCMS.Tests.Features.Config.ConfigCallers.ApplyAsync(client, new
            {
                version = 1,
                siteSettings = new Dictionary<string, object> { ["site"] = new { status = "Published", data = new Dictionary<string, object> { ["Name"] = "Shop", ["Tagline"] = "After" } } },
            });
            applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());

            await WorkflowProjectionProgress.WaitAsync(_fixture.Services);
            var stored = await callers.InTenantAsync(tenant, s => s.LoadAsync<WorkflowRun>(run.Id, Ct));
            stored!.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
        });
    }

    // ---- helpers ----------------------------------------------------------------------------------

    /// <summary>A registry answer with one package, so a sync makes one entry.</summary>
    private static string Packages(int downloads) =>
        $$"""{ "data": [ { "id": "BarakoCMS", "totalDownloads": {{downloads}}, "description": "Headless CMS" } ] }""";

    private async Task<string> StoreTypeAsync(params FieldDefinition[] fields) =>
        await Probe.StoreTypeAsync(_fixture, "wd", false, fields);

    private async Task<Guid> CreateAsync(string type, Dictionary<string, object> data) =>
        await Probe.CreateAsync(_fixture, await Probe.AdminAsync(_fixture), type, data, ContentStatus.Published);

    /// <summary>A parked run of the field wait, as the runner leaves one.</summary>
    private async Task<WorkflowRun> ParkAsync(Guid entry, string type, string expect, string? baseline, string? tenant = null)
    {
        var step = WorkflowStopHarness.Waiting("Wait");
        step.Status = AttemptStatus.Parked;
        step.Attempts = 1;
        step.Wait = new WorkflowWait
        {
            Kind = EntryFieldWaitTrigger.KindName,
            Key = EntryFieldWaitTrigger.KeyOf(entry),
            Expect = expect,
            Baseline = baseline,
            Description = "a field",
            Deadline = DateTimeOffset.UtcNow.AddHours(2),
            ParkedAt = DateTimeOffset.UtcNow,
        };

        return await _harness.SeedRunAsync(Guid.NewGuid(), entry, [step], shape: r => r.ContentType = type, tenant: tenant);
    }

    /// <summary>The fingerprint the wait takes as its baseline for the entry's stored value, as a step that began now would.</summary>
    private async Task<string> FingerprintOfAsync(string type, Guid entry, string field)
    {
        await using var session = _harness.Store.QuerySession();
        var definition = await session.Query<ContentTypeDefinition>().FirstAsync(d => d.Name == type, Ct);
        var stored = (await session.LoadAsync<Content>(entry, Ct))!;
        var declared = definition.Fields.First(f => f.Name == field);
        return EntryFieldValues.Fingerprint(declared, EntryFieldValues.ValueOf(stored, field));
    }

    private async Task<WorkflowResume?> ResumedByAsync(WorkflowRun run) =>
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait?.ResumedBy;

    /// <summary>Waits for the daemon's shard to pass everything written so far, then reads the run.</summary>
    private async Task<WorkflowResume?> ResumedAfterDispatchAsync(WorkflowRun run)
    {
        await WorkflowProjectionProgress.WaitAsync(_fixture.Services);
        return await ResumedByAsync(run);
    }

    /// <summary>Starts a field change through the route and runs its job to the end here, as the rollup tests do.</summary>
    private async Task ChangeFieldAsync(string type, string field, object body)
    {
        var client = Probe.ClientFor(_fixture, await Probe.AdminAsync(_fixture));
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, TestClientIp.Next());

        var res = await client.PostAsJsonAsync($"/api/content-types/{type}/fields/{field}/change", body, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.Accepted, await res.Content.ReadAsStringAsync(Ct));
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("change").GetProperty("id").GetGuid();

        await R.RunToEndAsync(_fixture, id);
    }
}
