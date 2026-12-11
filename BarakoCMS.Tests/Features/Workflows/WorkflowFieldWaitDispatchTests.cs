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
/// Not driven here: a field removal (a removed field is not a change, so no wait can be met by it, which
/// <c>WorkflowFieldWaitTests</c> pins), a collection sync and site settings. A sync needs a derived host
/// with a stubbed outbound source and a site settings write needs a managed tenant, and both raise the
/// same <c>ContentUpdated</c> as the update case here, which the shard routes by event type and not by
/// the write that raised it.
/// </para>
/// <para>
/// A run is seeded as parked, on a wait written for the state the write leaves, so that the signal is
/// the only thing that can end it while the hosted runner is stopped.
/// </para>
/// </remarks>
[Collection("Integration1")]
public class WorkflowFieldWaitDispatchTests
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

    // ---- helpers ----------------------------------------------------------------------------------

    private async Task<string> StoreTypeAsync(params FieldDefinition[] fields) =>
        await Probe.StoreTypeAsync(_fixture, "wd", false, fields);

    private async Task<Guid> CreateAsync(string type, Dictionary<string, object> data) =>
        await Probe.CreateAsync(_fixture, await Probe.AdminAsync(_fixture), type, data, ContentStatus.Published);

    /// <summary>A parked run of the field wait, as the runner leaves one.</summary>
    private async Task<WorkflowRun> ParkAsync(Guid entry, string type, string expect, string? baseline)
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

        return await _harness.SeedRunAsync(Guid.NewGuid(), entry, [step], shape: r => r.ContentType = type);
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

    private async Task ChangeFieldAsync(string type, string field, object body)
    {
        var client = Probe.ClientFor(_fixture, await Probe.AdminAsync(_fixture));
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, TestClientIp.Next());

        var res = await client.PostAsJsonAsync($"/api/content-types/{type}/fields/{field}/change", body, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.Accepted, await res.Content.ReadAsStringAsync(Ct));
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("change").GetProperty("id").GetGuid();

        for (var i = 0; i < 600; i++)
        {
            var status = await client.GetFromJsonAsync<JsonElement>($"/api/content-types/field-changes/{id}", Ct);
            if (status.GetProperty("state").GetString() == "completed")
            {
                return;
            }

            await Task.Delay(50, Ct);
        }

        throw new Xunit.Sdk.XunitException($"Field change {id} did not complete.");
    }
}
