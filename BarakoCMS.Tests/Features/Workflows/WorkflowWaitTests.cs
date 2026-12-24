using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.Tests.Features.Config;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1203, slice 1: a Wait step parks its run until an entry reaches a state or a deadline
/// passes, and the run resumes exactly once.
/// </summary>
/// <remarks>
/// Every run is seeded and driven by a runner of the test's own with the fixture's hosted runner
/// stopped, so what a run looks like after a drain is not a race with it. The deadline is moved into
/// the past on the stored run, since the shortest timeout a workflow may name is a minute. The run
/// is a Wait step and then a counting step, so "the run went on" and "it went on once" are both read
/// off the counter.
/// </remarks>
[Collection("Integration2")]
public class WorkflowWaitTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WorkflowStopHarness _harness = new(fixture);

    [Fact]
    public async Task A_run_parks_and_resumes_when_the_entry_reaches_the_state()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, StateWait("Approved"));
            await _harness.DrainAsync(run.Id);

            var parked = await _harness.LoadRunAsync(run.Id);
            parked.Status.Should().Be(RunStatus.Parked);
            parked.ParkedKey.Should().Be(entry.ToString("N"));
            parked.NextDueAt.Should().Be(parked.Actions[0].Wait!.Deadline, "the deadline is when the runner looks at it again");
            parked.Actions[0].Status.Should().Be(AttemptStatus.Parked);
            parked.Actions[0].LeasedBy.Should().BeNull("a parked step holds no lease");
            parked.Actions[0].LeaseExpiresAt.Should().BeNull();
            parked.Actions[1].Status.Should().Be(AttemptStatus.Pending, "nothing after a waiting step is offered");
            WorkflowStopHarness.TimesRun(parked.Actions[1]).Should().Be(0);

            await TransitionAsync(entry, "Approve");
            await UntilAsync(async () => (await _harness.LoadRunAsync(run.Id)).Actions[0].Status != AttemptStatus.Parked);
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.ParkedKey.Should().BeNull();
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet");
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
        done.Actions[0].Wait!.ResumedAt.Should().NotBeNull();
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task An_entry_already_in_the_state_does_not_park()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, StateWait("Waiting"));
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded);
        done.Actions[0].Wait.Should().BeNull();
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task The_deadline_takes_the_onTimeout_branch()
    {
        var (type, entry) = await StoreTicketAsync();
        var address = $"timeout-{Guid.NewGuid():N}@example.com";
        var parameters = StateWait("Approved");
        parameters["OnTimeout"] = JsonSerializer.Serialize(new[]
        {
            new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
        });
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, parameters);
            await _harness.DrainAsync(run.Id);
            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded);
        done.Actions[0].Outputs.Should().Contain("result", "TimedOut");
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
        fixture.Email.Messages.Count(m => m.To == address).Should().Be(1, "the timeout branch sends once");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    /// <summary>
    /// Queued from a stored workflow, so the policy is the one the definition gives a Wait that does not
    /// set one: Halt, and the step after it does not run.
    /// </summary>
    [Fact]
    public async Task A_deadline_with_no_onTimeout_fails_the_step_and_halts_the_run_by_default()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await QueueAsync(type, entry, StateWait("Approved"));
            run.Actions[0].OnFailure.Should().Be(WorkflowFailurePolicy.Halt, "a Wait that does not say halts the run");
            run.Actions[1].OnFailure.Should().Be(WorkflowFailurePolicy.Continue);

            await _harness.DrainAsync(run.Id);
            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        var wait = done.Actions[0];
        wait.Status.Should().Be(AttemptStatus.Failed);
        wait.Error.Should().Contain("timed out");
        wait.Retryable.Should().BeFalse("waiting again would time out the same way");
        wait.Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
        done.Actions[1].Status.Should().Be(AttemptStatus.Skipped);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(0, "wait for the approval, then send, must not send without it");
    }

    [Fact]
    public async Task A_wait_set_to_continue_lets_the_next_step_run_after_a_timeout()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await QueueAsync(type, entry, StateWait("Approved"), WorkflowFailurePolicy.Continue);
            run.Actions[0].OnFailure.Should().Be(WorkflowFailurePolicy.Continue);

            await _harness.DrainAsync(run.Id);
            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1, "the author said to carry on");
    }

    /// <summary>
    /// A signal that never arrives (the projection logs and drops one it cannot deliver) does not turn a
    /// met wait into a timeout: the deadline reads the entry first.
    /// </summary>
    [Fact]
    public async Task A_deadline_finds_the_state_reached_when_no_signal_arrived()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, StateWait("Approved"));
            await _harness.DrainAsync(run.Id);

            // Written straight to the document, so no ContentTransitioned event is raised and nothing signals.
            await SetStateAsync(entry, "Approved");

            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    /// <summary>
    /// For the entry state trigger a signal says look again. The state is read now, so a transition
    /// time from a clock running behind the runner's does not drop it.
    /// </summary>
    [Fact]
    public async Task A_signal_resumes_a_run_when_the_state_holds_whatever_its_timestamp_says()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, StateWait("Approved"));
            await _harness.DrainAsync(run.Id);
            await SetStateAsync(entry, "Approved");

            using var scope = fixture.Services.CreateScope();
            woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
                .SignalAsync(EntryStateWaitTrigger.KindName, entry.ToString("N"), "Approved", DateTimeOffset.UtcNow.AddHours(-2), Ct);
            await _harness.DrainAsync(run.Id);
        });

        woken.Should().Be(1);
        (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Succeeded);
    }

    /// <summary>
    /// The condition and the deadline arrive together. Each is one write of the run, so one lands and
    /// the other finds the attempt no longer parked, and the step after the wait runs once.
    /// </summary>
    [Fact]
    public async Task The_condition_and_the_deadline_racing_resume_the_run_once()
    {
        var runs = new List<WorkflowRun>();

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            for (var i = 0; i < 6; i++)
            {
                var (type, entry) = await StoreTicketAsync();
                var run = await SeedAsync(entry, type, StateWait("Approved"));
                await _harness.DrainAsync(run.Id);
                await ExpireAsync(run.Id);
                runs.Add(run);

                using var scope = fixture.Services.CreateScope();
                var waits = scope.ServiceProvider.GetRequiredService<WorkflowWaits>();
                var runner = _harness.NewRunner();

                // Both start from one signal, so the two writes meet instead of one finishing first.
                var start = new TaskCompletionSource();
                var condition = Task.Run(async () =>
                {
                    await start.Task;
                    return await waits.ResumeAsync(run.Id, WorkflowResume.ConditionMet, w => w.ResumedBy is null, Ct);
                }, Ct);
                var deadline = Task.Run(async () =>
                {
                    await start.Task;
                    return await runner.RunOnceAsync(Ct);
                }, Ct);

                start.SetResult();
                await Task.WhenAll(condition, deadline);

                await _harness.DrainAsync(run.Id);
            }
        });

        foreach (var seeded in runs)
        {
            var done = await _harness.LoadRunAsync(seeded.Id);
            done.Actions[0].Wait!.ResumedBy.Should().NotBeNull();
            done.Actions[0].Attempts.Should().Be(2, "one try to park and one after the resume, whichever won");
            WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1, "the step after the wait ran once");
        }
    }

    [Fact]
    public async Task A_second_claimer_does_not_resume_the_run_twice()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;
        bool[] resumed = [];

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, StateWait("Approved"));
            await _harness.DrainAsync(run.Id);

            using var one = fixture.Services.CreateScope();
            using var two = fixture.Services.CreateScope();
            var first = one.ServiceProvider.GetRequiredService<WorkflowWaits>();
            var second = two.ServiceProvider.GetRequiredService<WorkflowWaits>();

            var start = new TaskCompletionSource();
            var both = new[] { first, second }.Select(waits => Task.Run(async () =>
            {
                await start.Task;
                return await waits.ResumeAsync(run.Id, WorkflowResume.ConditionMet, w => w.ResumedBy is null, Ct);
            }, Ct)).ToArray();

            start.SetResult();
            resumed = await Task.WhenAll(both);

            await _harness.DrainAsync(run.Id);
        });

        resumed.Count(r => r).Should().Be(1, "one write of the run lands");
        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task Two_runners_at_a_passed_deadline_run_the_timeout_once()
    {
        var (type, entry) = await StoreTicketAsync();
        var address = $"twice-{Guid.NewGuid():N}@example.com";
        var parameters = StateWait("Approved");
        parameters["OnTimeout"] = JsonSerializer.Serialize(new[]
        {
            new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
        });
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, parameters);
            await _harness.DrainAsync(run.Id);
            await ExpireAsync(run.Id);

            var start = new TaskCompletionSource();
            var runners = new[] { _harness.NewRunner(), _harness.NewRunner() }.Select(each => Task.Run(async () =>
            {
                await start.Task;
                return await each.RunOnceAsync(Ct);
            }, Ct)).ToArray();

            start.SetResult();
            await Task.WhenAll(runners);
            await _harness.DrainAsync(run.Id);
        });

        fixture.Email.Messages.Count(m => m.To == address).Should().Be(1);
        (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Succeeded);
    }

    /// <summary>
    /// What a restart keeps is what is stored. A host that never saw the run resumes it from the
    /// database alone, and the run is not due before its deadline and not lost after.
    /// </summary>
    [Fact]
    public async Task A_parked_run_survives_a_host_restart()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, StateWait("Approved"));
            await _harness.DrainAsync(run.Id);
        });

        // A host started after the run was parked: same database, nothing in memory from before.
        var restarted = fixture.WithWebHostBuilder(_ => { });
        var services = restarted.Services;

        var runner = new WorkflowRunner(
            services,
            services.GetRequiredService<ILogger<WorkflowRunner>>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<barakoCMS.Features.Workflows.WorkflowMetrics>());

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await runner.RunOnceAsync(Ct);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "not due, so a restart leaves it alone");

            // A signal for the entry state trigger says look again, and the entry is read: it has to be in the
            // state. Set on the document, so the only thing that wakes the run is the restarted host's signal.
            await SetStateAsync(entry, "Approved");

            using (var scope = services.CreateScope())
            {
                var woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
                    .SignalAsync(EntryStateWaitTrigger.KindName, entry.ToString("N"), "Approved", DateTimeOffset.UtcNow.AddSeconds(1), Ct);
                woken.Should().Be(1);
            }

            while (await runner.RunOnceAsync(Ct))
            {
            }

            var done = await _harness.LoadRunAsync(run.Id);
            done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded);
            WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
        });
    }

    [Fact]
    public async Task A_signal_does_not_resume_a_run_while_the_entry_is_not_in_the_state()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, StateWait("Approved"));
            await _harness.DrainAsync(run.Id);

            using var scope = fixture.Services.CreateScope();
            var woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
                .SignalAsync(EntryStateWaitTrigger.KindName, entry.ToString("N"), "Approved", DateTimeOffset.UtcNow.AddHours(-1), Ct);
            woken.Should().Be(0, "the entry is not in the state, so a replayed or old event does not resume the run");

            var wrongState = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
                .SignalAsync(EntryStateWaitTrigger.KindName, entry.ToString("N"), "Rejected", DateTimeOffset.UtcNow.AddSeconds(1), Ct);
            wrongState.Should().Be(0, "the entry is still in another state");
        });

        (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);
    }

    [Fact]
    public async Task A_cancelled_run_that_is_parked_stops_waiting()
    {
        var (type, entry) = await StoreTicketAsync();
        var admin = await _harness.AdminAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, StateWait("Approved"));
            await _harness.DrainAsync(run.Id);

            (await admin.PostAsync($"/api/workflow-runs/{run.Id}/cancel", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
            await _harness.DrainAsync(run.Id);
        });

        var stopped = await _harness.LoadRunAsync(run.Id);
        stopped.Status.Should().Be(RunStatus.Cancelled);
        stopped.ParkedKey.Should().BeNull();
        stopped.Actions[0].Status.Should().Be(AttemptStatus.Cancelled);
        WorkflowStopHarness.TimesRun(stopped.Actions[1]).Should().Be(0);
    }

    [Fact]
    public async Task A_retried_wait_waits_again_with_a_new_deadline()
    {
        var (type, entry) = await StoreTicketAsync();
        var admin = await _harness.AdminAsync();
        WorkflowRun run = null!;
        DateTimeOffset retriedAt = default;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await QueueAsync(type, entry, StateWait("Approved"));
            await _harness.DrainAsync(run.Id);
            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);

            var timedOut = await _harness.LoadRunAsync(run.Id);
            timedOut.Actions[0].Status.Should().Be(AttemptStatus.Failed, "the wait timed out with no OnTimeout");
            timedOut.Actions[1].Status.Should().Be(AttemptStatus.Skipped, "a Wait halts the run by default");
            timedOut.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);

            retriedAt = DateTimeOffset.UtcNow;
            var res = await admin.PostAsync($"/api/workflow-runs/{run.Id}/actions/0/retry", null, Ct);
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
            await _harness.DrainAsync(run.Id);
        });

        var again = await _harness.LoadRunAsync(run.Id);
        again.Status.Should().Be(RunStatus.Parked, again.Actions[0].Error);
        again.Actions[0].Status.Should().Be(AttemptStatus.Parked);
        again.Actions[0].Wait!.ResumedBy.Should().BeNull("the retry is a new wait, not the one that timed out");
        again.Actions[0].Wait!.Deadline.Should().BeAfter(retriedAt.AddHours(1), "the deadline counts from the retry");
        again.NextDueAt.Should().Be(again.Actions[0].Wait!.Deadline);
        again.Actions[1].Status.Should().Be(AttemptStatus.Pending, "the step after the wait waits behind it again");
        WorkflowStopHarness.TimesRun(again.Actions[1]).Should().Be(0);
    }

    /// <summary>
    /// The export leaves onFailure out where it is the default for the action's type (Halt for a Wait,
    /// Continue for the rest) and writes it where the author chose the other, and the exported document
    /// applies as no change.
    /// </summary>
    [Fact]
    public async Task The_config_export_writes_onFailure_only_where_it_is_not_the_default()
    {
        var callers = new ConfigCallers(fixture);
        var tenant = await callers.TenantAsync();
        var type = TestNames.Compact("ticket");
        var definition = ConfigCallers.Type(type, ("Name", "string"));
        definition.Lifecycle = new LifecycleDefinition { States = ["Waiting", "Approved"], InitialState = "Waiting" };
        await callers.StoreInTenantAsync(tenant, definition);
        var client = await callers.SuperAdminAsync(tenant);

        var name = TestNames.Compact("waits-");
        var hook = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/wait" };
        var wait = new Dictionary<string, string> { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "2h" };
        var document = new
        {
            version = 1,
            workflows = new Dictionary<string, object>
            {
                [name] = new
                {
                    triggerContentTypes = new[] { type },
                    triggerEvents = new[] { WorkflowEvents.Created },
                    actions = new object[]
                    {
                        new { type = "Wait", parameters = wait },
                        new { type = "Wait", parameters = wait, onFailure = "Continue" },
                        new { type = "Webhook", parameters = hook },
                        new { type = "Webhook", parameters = hook, onFailure = "Halt" },
                    },
                },
            },
        };

        var (applied, body) = await ConfigCallers.ApplyAsync(client, document);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());

        var (_, export) = await ConfigCallers.ExportAsync(client, "workflows");
        var actions = export.GetProperty("workflows").GetProperty(name).GetProperty("actions").EnumerateArray().ToList();
        actions.Should().HaveCount(4);
        string? Policy(JsonElement action) =>
            action.TryGetProperty("onFailure", out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : null;
        actions.Select(Policy).Should().Equal(null, "Continue", null, "Halt");

        var (planned, plan) = await ConfigCallers.PlanAsync(client, new { version = 1, workflows = JsonSerializer.Deserialize<JsonElement>(export.GetProperty("workflows").GetRawText()) });
        planned.StatusCode.Should().Be(HttpStatusCode.OK);
        ConfigCallers.Changes(plan).Should().BeEmpty("the exported document applies as no change");

        var (again, replan) = await ConfigCallers.PlanAsync(client, document);
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        ConfigCallers.Changes(replan).Should().BeEmpty("the document it came from applies as no change too");
    }

    [Theory]
    [InlineData("31d")]
    [InlineData("721h")]
    [InlineData("0m")]
    [InlineData("30s")]
    [InlineData("two days")]
    [InlineData("")]
    public async Task A_timeout_outside_the_bounds_is_refused_at_save(string timeout)
    {
        var errors = await ErrorsAsync(WaitWorkflow(new()
        {
            ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = timeout,
        }));

        errors.Should().Contain(e => e.Contains("Timeout"), "the refusal names the parameter");
    }

    [Fact]
    public async Task The_longest_timeout_is_accepted_at_save()
    {
        var errors = await ErrorsAsync(WaitWorkflow(new()
        {
            ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "30d",
        }));

        errors.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_trigger_and_a_missing_state_are_refused_at_save()
    {
        (await ErrorsAsync(WaitWorkflow(new() { ["Until"] = "Nope", ["Timeout"] = "1h" })))
            .Should().Contain(e => e.Contains("Until must be one of") && e.Contains("EntryState"));

        (await ErrorsAsync(WaitWorkflow(new() { ["Until"] = "EntryState", ["Timeout"] = "1h" })))
            .Should().Contain(e => e.Contains("State is required"));

        (await ErrorsAsync(WaitWorkflow(new() { ["Timeout"] = "1h" })))
            .Should().Contain(e => e.Contains("Until"));
    }

    [Fact]
    public async Task A_wait_cannot_be_the_undo_of_another_step()
    {
        var workflow = new WorkflowDefinition
        {
            Name = $"wait-undo-{Guid.NewGuid():N}"[..24],
            TriggerContentType = "ticket",
            TriggerEvent = WorkflowEvents.Created,
            Actions =
            [
                new WorkflowAction
                {
                    Type = "Email",
                    Parameters = new() { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" },
                    Compensate = new WorkflowCompensation
                    {
                        Type = "Wait",
                        Parameters = new() { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h" },
                    },
                },
            ],
        };

        (await ErrorsAsync(workflow)).Should().Contain(e => e.Contains("cannot be a Wait"));
    }

    [Fact]
    public async Task The_actions_list_names_wait_and_its_parameters()
    {
        var admin = await _harness.AdminAsync();

        var res = await admin.GetAsync("/api/workflows/actions", Ct);
        var body = await res.Content.ReadAsStringAsync(Ct);

        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        var wait = doc.RootElement.EnumerateArray().Single(a => a.GetProperty("type").GetString() == "Wait");

        var required = wait.GetProperty("requiredParameters").EnumerateArray().Select(p => p.GetString()).ToList();
        var optional = wait.GetProperty("optionalParameters").EnumerateArray().Select(p => p.GetString()).ToList();
        required.Should().BeEquivalentTo("Timeout", "Until");
        optional.Should().Contain(["State", "Target", "ContentType", "OnTimeout"]);
    }

    /// <summary>
    /// The tenant's bound on waiting runs. The limit is set to one above what is parked now, so the
    /// first park fits and the second is refused with the reason, as a failure that is not retried.
    /// </summary>
    [Fact]
    public async Task The_most_waiting_runs_a_tenant_may_have_is_counted_per_tenant_and_enforced_when_a_run_parks()
    {
        var (type, entry) = await StoreTicketAsync();
        // Parked runs in another tenant are not this tenant's: counted across tenants they would fill the bound.
        var elsewhere = $"cap-{Guid.NewGuid():N}"[..20];
        for (var i = 0; i < 5; i++) await SeedParkedAsync(tenant: elsewhere);

        var already = await ParkedCountAsync();
        var runner = _harness.NewRunnerWith(new() { [WorkflowWaitLimits.MaxWaitingRunsKey] = (already + 1).ToString() });
        WorkflowRun first = null!, second = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            first = await SeedAsync(entry, type, StateWait("Approved"));
            second = await SeedAsync(entry, type, StateWait("Approved"));

            await runner.RunOnceAsync(Ct);
            await runner.RunOnceAsync(Ct);
            await runner.RunOnceAsync(Ct);

            var all = new[] { await _harness.LoadRunAsync(first.Id), await _harness.LoadRunAsync(second.Id) };
            all.Count(r => r.Status == RunStatus.Parked).Should().Be(1, "one of the two fits under the bound");

            var refused = all.Single(r => r.Status != RunStatus.Parked).Actions[0];
            refused.Status.Should().Be(AttemptStatus.Pending, "a refused park is tried again after the usual backoff");
            refused.Error.Should().Contain("runs waiting");
            refused.Attempts.Should().Be(1);
            refused.NextAttemptAt.Should().BeAfter(DateTimeOffset.UtcNow);
            refused.Wait.Should().BeNull("a refused park stores no wait");
        });
    }

    [Fact]
    public async Task The_bound_reads_from_configuration_and_defaults_to_a_thousand()
    {
        WorkflowWaitLimits.MaxWaitingRuns(new ConfigurationBuilder().Build()).Should().Be(1000);
        WorkflowWaitLimits.MaxWaitingRuns(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [WorkflowWaitLimits.MaxWaitingRunsKey] = "7" })
            .Build()).Should().Be(7);
        WorkflowWaitLimits.MaxTimeout.Should().Be(TimeSpan.FromDays(30));
        await Task.CompletedTask;
    }

    /// <summary>
    /// A module registers a wait trigger the way it registers an action. This one is added through the
    /// same registry a module's <c>ConfigureWorkflowWaits</c> gets, on a host of its own, and a signal
    /// naming its kind and key resumes the run.
    /// </summary>
    [Fact]
    public async Task A_trigger_a_module_registered_parks_and_resumes_a_run()
    {
        var gate = NewGate();
        var host = fixture.WithWebHostBuilder(b => b.ConfigureServices(services =>
            new ModuleWorkflowWaitRegistry().For(services, new TestModule("Test")).Add<GateTrigger>("Test.Gate")));
        var services = host.Services;
        var entry = await _harness.StoreContentAsync();
        WorkflowRun run = null!;

        var runner = new WorkflowRunner(
            services,
            services.GetRequiredService<ILogger<WorkflowRunner>>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<barakoCMS.Features.Workflows.WorkflowMetrics>());

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, "article", new() { ["Until"] = "Test.Gate", ["Gate"] = gate, ["Timeout"] = "2h" });

            while (await runner.RunOnceAsync(Ct))
            {
                if (!await AnyDueAsync(run.Id)) break;
            }

            var parked = await _harness.LoadRunAsync(run.Id);
            parked.Status.Should().Be(RunStatus.Parked);
            parked.ParkedKey.Should().Be(gate);
            parked.Actions[0].Wait!.Kind.Should().Be("Test.Gate");
            parked.Actions[0].Wait!.Description.Should().Be($"the gate '{gate}' to open");

            GateTrigger.Open(gate);
            using (var scope = services.CreateScope())
            {
                var woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
                    .SignalAsync("Test.Gate", gate, null, null, Ct);
                woken.Should().Be(1);
            }

            while (await runner.RunOnceAsync(Ct))
            {
                if (!await AnyDueAsync(run.Id)) break;
            }
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task A_module_trigger_whose_gate_is_already_open_does_not_park()
    {
        var gate = NewGate();
        GateTrigger.Open(gate);
        var host = fixture.WithWebHostBuilder(b => b.ConfigureServices(services =>
            new ModuleWorkflowWaitRegistry().For(services, new TestModule("Test")).Add<GateTrigger>("Test.Gate")));
        var services = host.Services;
        var entry = await _harness.StoreContentAsync();
        WorkflowRun run = null!;

        var runner = new WorkflowRunner(
            services,
            services.GetRequiredService<ILogger<WorkflowRunner>>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<barakoCMS.Features.Workflows.WorkflowMetrics>());

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, "article", new() { ["Until"] = "Test.Gate", ["Gate"] = gate, ["Timeout"] = "2h" });

            while (await runner.RunOnceAsync(Ct))
            {
                if (!await AnyDueAsync(run.Id)) break;
            }
        });

        (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Succeeded);
    }

    [Theory]
    [InlineData("Gate")]
    [InlineData("Other.Gate")]
    [InlineData("Test.")]
    [InlineData("EntryState")]
    [InlineData("EntryField")]
    [InlineData("ActionLink")]
    public void A_module_trigger_outside_its_prefix_or_a_core_kind_is_refused(string kind)
    {
        var add = () => new ModuleWorkflowWaitRegistry().For(new ServiceCollection(), new TestModule("Test")).Add<GateTrigger>(kind);

        add.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Two_modules_cannot_add_the_same_kind()
    {
        var registry = new ModuleWorkflowWaitRegistry();
        var services = new ServiceCollection();
        registry.For(services, new TestModule("Test")).Add<GateTrigger>("Test.Gate");

        var again = () => registry.For(services, new TestModule("Test")).Add<GateTrigger>("Test.Gate");

        again.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("already added");
    }

    /// <summary>The wait of a step that is not a first call is refused, since only a first call may park.</summary>
    [Fact]
    public void A_parked_result_reads_as_parked_and_as_a_failure_nobody_retries()
    {
        var wait = new WorkflowWait { Kind = "EntryState", Key = "k", Deadline = DateTimeOffset.UtcNow.AddHours(1) };

        var result = WorkflowActionResult.Park(wait);

        result.Parked.Should().BeTrue();
        result.Wait.Should().BeSameAs(wait);
        result.Succeeded.Should().BeFalse("an older host reading the result sees a step that did not succeed");
        result.Retryable.Should().BeFalse();
        WorkflowActionResult.Success().Parked.Should().BeFalse();
        WorkflowActionResult.PermanentFailure("no").Parked.Should().BeFalse();
    }

    [Fact]
    public void A_run_with_a_parked_attempt_is_parked_until_what_is_before_it_finishes()
    {
        var run = new WorkflowRun
        {
            Actions =
            [
                new WorkflowActionAttempt { Ordinal = 0, Status = AttemptStatus.Pending },
                new WorkflowActionAttempt
                {
                    Ordinal = 1,
                    Status = AttemptStatus.Parked,
                    Wait = new WorkflowWait { Kind = "EntryState", Key = "k", Deadline = DateTimeOffset.UtcNow.AddHours(1) },
                },
            ],
        };

        run.Recompute();
        run.Status.Should().Be(RunStatus.Running, "an earlier step still has to run, and a step has already started, so the run is not Parked");

        run.Actions[0].Status = AttemptStatus.Succeeded;
        run.Actions[0].CompletedAt = DateTimeOffset.UtcNow;
        run.Recompute();
        run.Status.Should().Be(RunStatus.Parked);
        run.ParkedKey.Should().Be("k");
    }

    private static int _gates;

    // Short and plain: a long hex name in a description is redacted as if it were a credential.
    private static string NewGate() => $"gate-{Interlocked.Increment(ref _gates)}";

    /// <summary>
    /// The signal comes from the other tenant's scope, with a run on the same key in the default tenant.
    /// A read of the key that ignored the scope's tenant reads the default tenant's run and not this
    /// one, and a resume that ignored it loads nothing, so either guard taken out leaves the run in
    /// this tenant parked and the count at nought.
    /// </summary>
    [Fact]
    public async Task A_transition_in_one_tenant_does_not_wake_a_run_parked_in_another()
    {
        var key = Guid.NewGuid().ToString("N");
        var other = $"iso-{Guid.NewGuid():N}"[..20];
        WorkflowRun here = null!, there = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            here = await SeedParkedAsync(kind: "Iso.Kind", key: key);
            there = await SeedParkedAsync(kind: "Iso.Kind", key: key, tenant: other);

            using var scope = fixture.Services.CreateScopeForTenant(other);
            woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>().SignalAsync("Iso.Kind", key, null, null, Ct);

            woken.Should().Be(1, "the run on the key in the signal's own tenant is resumed");
            (await _harness.LoadRunAsync(here.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "the same key in another tenant is another wait");

            await using var session = _harness.Store.QuerySession(other);
            (await session.LoadAsync<WorkflowRun>(there.Id, Ct))!.Actions[0].Status.Should().Be(AttemptStatus.Pending);
        });
    }

    /// <summary>
    /// A trigger that reads the truth. The signal resumes a page of runs itself and marks the rest due,
    /// so the projection's work is bounded, and the runner resumes the marked ones by asking the entry.
    /// A run on the same key in another tenant is not marked.
    /// </summary>
    [Fact]
    public async Task A_signal_resumes_a_page_itself_and_hands_the_rest_to_the_runner()
    {
        const int extra = 7;
        var (type, entry) = await StoreTicketAsync();
        var key = entry.ToString("N");
        var other = $"hand-{Guid.NewGuid():N}"[..20];
        var runs = Enumerable.Range(0, WorkflowWaitLimits.MaxSignalFanOut + extra).Select(_ => WaitingOn(entry, type, "Approved")).ToList();
        var elsewhere = WaitingOn(entry, type, "Approved");
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await using (var session = _harness.Store.LightweightSession())
            {
                foreach (var run in runs) session.Store(run);
                await session.SaveChangesAsync(Ct);
            }

            await using (var there = _harness.Store.LightweightSession(other))
            {
                there.Store(elsewhere);
                await there.SaveChangesAsync(Ct);
            }

            await SetStateAsync(entry, "Approved");

            using (var scope = fixture.Services.CreateScope())
            {
                woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
                    .SignalAsync(EntryStateWaitTrigger.KindName, key, "Approved", null, Ct);
            }

            var now = DateTimeOffset.UtcNow;
            var after = new List<WorkflowRun>();
            foreach (var run in runs) after.Add(await _harness.LoadRunAsync(run.Id));

            after.Count(r => r.Actions[0].Wait!.ResumedBy == WorkflowResume.ConditionMet).Should().Be(WorkflowWaitLimits.MaxSignalFanOut);
            var handed = after.Where(r => r.Actions[0].Status == AttemptStatus.Parked).ToList();
            handed.Should().HaveCount(extra);
            handed.Should().OnlyContain(r => WorkflowRunner.MarkedBySignal(r, now), "the runs past the page are due for the runner now");

            await using (var there = _harness.Store.QuerySession(other))
            {
                var untouched = (await there.LoadAsync<WorkflowRun>(elsewhere.Id, Ct))!;
                untouched.NextDueAt.Should().Be(untouched.Actions[0].Wait!.Deadline, "a signal in one tenant marks nothing in another");
            }

            await _harness.DrainAsync([.. runs.Select(r => r.Id)]);
        });

        woken.Should().Be(WorkflowWaitLimits.MaxSignalFanOut, "the count is of the runs the signal resumed itself");

        foreach (var run in runs)
        {
            var done = await _harness.LoadRunAsync(run.Id);
            done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
            done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        }
    }

    /// <summary>
    /// The runner asks the entry for a run a signal marked, and one whose entry is not in the state goes
    /// back to its deadline instead of being resumed.
    /// </summary>
    [Fact]
    public async Task A_marked_run_whose_wait_is_not_met_goes_back_to_its_deadline()
    {
        var (type, entry) = await StoreTicketAsync();
        var run = WaitingOn(entry, type, "Approved");
        run.NextDueAt = WorkflowRun.DueAtOnce;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await using (var session = _harness.Store.LightweightSession())
            {
                session.Store(run);
                await session.SaveChangesAsync(Ct);
            }

            WorkflowRunner.MarkedBySignal(await _harness.LoadRunAsync(run.Id), DateTimeOffset.UtcNow).Should().BeTrue();
            await _harness.DrainAsync(run.Id);
        });

        var after = await _harness.LoadRunAsync(run.Id);
        after.Actions[0].Status.Should().Be(AttemptStatus.Parked);
        after.Actions[0].Wait!.ResumedBy.Should().BeNull();
        after.NextDueAt.Should().Be(after.Actions[0].Wait!.Deadline);
    }

    /// <summary>
    /// The condition of one expected value cannot be read. The runs that wait for another value are
    /// still resumed, and the ones it failed on are marked due for the runner rather than dropped.
    /// </summary>
    [Fact]
    public async Task A_wait_whose_condition_cannot_be_read_does_not_stop_the_others()
    {
        var key = NewGate();
        var host = fixture.WithWebHostBuilder(b => b.ConfigureServices(services =>
            new ModuleWorkflowWaitRegistry().For(services, new TestModule("Test")).Add<FlakyTrigger>("Test.Flaky")));
        var services = host.Services;
        WorkflowRun fine = null!, broken = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            broken = await SeedParkedAsync(kind: "Test.Flaky", key: key, expect: FlakyTrigger.Throws);
            fine = await SeedParkedAsync(kind: "Test.Flaky", key: key, expect: "ok");

            using (var scope = services.CreateScope())
            {
                woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>().SignalAsync("Test.Flaky", key, null, null, Ct);
            }

            // Read before the fixture's runner starts again: it has no such trigger and would put the
            // run back to its deadline.
            woken.Should().Be(1);
            (await _harness.LoadRunAsync(fine.Id)).Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);

            var left = await _harness.LoadRunAsync(broken.Id);
            left.Actions[0].Status.Should().Be(AttemptStatus.Parked);
            WorkflowRunner.MarkedBySignal(left, DateTimeOffset.UtcNow).Should().BeTrue("a run the signal failed on is handed to the runner");
        });
    }

    [Fact]
    public async Task A_signal_reads_every_run_parked_on_the_key_not_only_the_first_pages()
    {
        var key = Guid.NewGuid().ToString("N");
        var ids = new List<Guid>();
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await using (var session = _harness.Store.LightweightSession())
            {
                for (var i = 0; i < 620; i++)
                {
                    var run = NewParkedRun(kind: "Fan.Out", key: key);
                    session.Store(run);
                    ids.Add(run.Id);
                }

                await session.SaveChangesAsync(Ct);
            }

            try
            {
                using var scope = fixture.Services.CreateScope();
                woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>().SignalAsync("Fan.Out", key, null, null, Ct);
            }
            finally
            {
                await using var cleanup = _harness.Store.LightweightSession();
                foreach (var id in ids) cleanup.Delete<WorkflowRun>(id);
                await cleanup.SaveChangesAsync(Ct);
            }
        });

        woken.Should().Be(620, "no run is dropped by a cap on one signal");
    }

    [Fact]
    public async Task A_workflow_switched_off_while_a_run_waits_cancels_it_at_the_deadline()
    {
        var workflowId = await _harness.StoreWorkflowAsync();
        var admin = await _harness.AdminAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedParkedAsync(workflowId: workflowId);
            (await admin.PutAsJsonAsync($"/api/workflows/{workflowId}/enabled", new { enabled = false }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Cancelled);
        done.Actions[0].Status.Should().Be(AttemptStatus.Cancelled);
        done.ParkedKey.Should().BeNull();
    }

    [Fact]
    public async Task Deleting_the_workflow_of_a_waiting_run_cancels_it()
    {
        var workflowId = await _harness.StoreWorkflowAsync();
        var admin = await _harness.AdminAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedParkedAsync(workflowId: workflowId);
            (await admin.DeleteAsync($"/api/workflows/{workflowId}", Ct)).IsSuccessStatusCode.Should().BeTrue();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Cancelled);
        done.ParkedKey.Should().BeNull();
    }

    [Fact]
    public async Task The_retry_endpoint_refuses_an_action_that_is_waiting()
    {
        var admin = await _harness.AdminAsync();
        var run = await SeedParkedAsync();

        var res = await admin.PostAsync($"/api/workflow-runs/{run.Id}/actions/0/retry", null, Ct);
        var body = await res.Content.ReadAsStringAsync(Ct);

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("waiting");
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);
    }

    [Fact]
    public async Task The_run_read_gives_the_wait_and_never_its_key()
    {
        var admin = await _harness.AdminAsync();
        var key = Guid.NewGuid().ToString("N");
        var run = await SeedParkedAsync(key: key);

        var res = await admin.GetAsync($"/api/workflow-runs/{run.Id}", Ct);
        var body = await res.Content.ReadAsStringAsync(Ct);

        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(key, "what a signal finds the wait by is not served");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("status").GetString().Should().Be("Parked");
        doc.RootElement.GetProperty("wait").GetProperty("deadline").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UtcNow);
        doc.RootElement.GetProperty("actions")[0].GetProperty("wait").GetProperty("kind").GetString().Should().Be("EntryState");
    }

    [Fact]
    public async Task A_wait_inside_a_branch_is_refused_at_save_at_any_depth()
    {
        string Branch(params object[] children) => JsonSerializer.Serialize(children);
        var wait = new { Type = "Wait", Parameters = new Dictionary<string, string> { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h" } };

        var then = WaitWorkflow(new() { ["Condition"] = "{{status}} == Published", ["ThenActions"] = Branch(wait) });
        then.Actions[0].Type = "Conditional";
        (await ErrorsAsync(then)).Should().Contain(e => e.Contains("ThenActions[0].type") && e.Contains("cannot be inside a branch"));

        var otherwise = WaitWorkflow(new() { ["Condition"] = "{{status}} == Published", ["ElseActions"] = Branch(wait) });
        otherwise.Actions[0].Type = "Conditional";
        (await ErrorsAsync(otherwise)).Should().Contain(e => e.Contains("ElseActions[0].type"));

        var onTimeout = StateWait("Approved");
        onTimeout["OnTimeout"] = Branch(wait);
        (await ErrorsAsync(WaitWorkflow(onTimeout))).Should().Contain(e => e.Contains("OnTimeout[0].type"));

        var nested = new
        {
            Type = "Conditional",
            Parameters = new Dictionary<string, string> { ["Condition"] = "{{status}} == Published", ["ThenActions"] = Branch(wait) },
        };
        var deep = WaitWorkflow(new() { ["Condition"] = "{{status}} == Published", ["ThenActions"] = Branch(nested) });
        deep.Actions[0].Type = "Conditional";
        (await ErrorsAsync(deep)).Should().Contain(e => e.Contains("ThenActions[0].parameters.ThenActions[0].type"));

        // Deeper than the warnings look, which stop at WorkflowSchemaValidator.MaxWarningDepth.
        const int levels = WorkflowSchemaValidator.MaxWarningDepth + 3;
        object inner = wait;
        for (var level = 0; level < levels; level++)
        {
            inner = new
            {
                Type = "Conditional",
                Parameters = new Dictionary<string, string> { ["Condition"] = "{{status}} == Published", ["ThenActions"] = Branch(inner) },
            };
        }

        var deepest = WaitWorkflow(new() { ["Condition"] = "{{status}} == Published", ["ThenActions"] = Branch(inner) });
        deepest.Actions[0].Type = "Conditional";
        var path = "actions[0]" + string.Concat(Enumerable.Repeat(".parameters.ThenActions[0]", levels + 1)) + ".type";
        (await ErrorsAsync(deepest)).Should().Contain(e => e.StartsWith(path + ":") && e.Contains("cannot be inside a branch"));
    }

    [Fact]
    public async Task A_wait_on_an_entry_state_with_no_target_is_refused_in_a_workflow_that_only_a_clock_starts()
    {
        var clock = WaitWorkflow(StateWait("Approved"));
        clock.TriggerEvent = WorkflowEvents.Schedule;
        clock.Schedule = "0 9 * * *";

        (await ErrorsAsync(clock)).Should().Contain(e => e.Contains("has no entry") && e.Contains("Target"));

        clock.Actions[0].Parameters["Target"] = Guid.NewGuid().ToString();
        clock.Actions[0].Parameters["ContentType"] = "ticket";
        (await ErrorsAsync(clock)).Should().NotContain(e => e.Contains("has no entry"));
    }

    [Fact]
    public async Task A_run_with_no_entry_refuses_a_wait_with_no_target()
    {
        using var scope = fixture.Services.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<EntryStateWaitTrigger>(scope.ServiceProvider);

        var target = await trigger.OpenAsync(Context(new() { ["State"] = "Approved" }, new Content { Id = Guid.Empty, ContentType = "ticket" }), Ct);

        target.Problem.Should().Contain("no entry");
    }

    [Fact]
    public async Task Every_reason_a_target_cannot_be_waited_on_gets_the_same_answer()
    {
        var (type, entry) = await StoreTicketAsync();
        using var scope = fixture.Services.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<EntryStateWaitTrigger>(scope.ServiceProvider);
        var subject = new Content { Id = Guid.NewGuid(), ContentType = type };

        var missing = await trigger.OpenAsync(Context(new() { ["State"] = "Approved", ["Target"] = Guid.NewGuid().ToString(), ["ContentType"] = type }, subject), Ct);
        var notAnId = await trigger.OpenAsync(Context(new() { ["State"] = "Approved", ["Target"] = "nope", ["ContentType"] = type }, subject), Ct);
        var wrongType = await trigger.OpenAsync(Context(new() { ["State"] = "Approved", ["Target"] = entry.ToString(), ["ContentType"] = "something-else" }, subject), Ct);
        var otherBranch = await trigger.OpenAsync(Context(new() { ["State"] = "Approved", ["Target"] = entry.ToString(), ["ContentType"] = type },
            new Content { Id = Guid.NewGuid(), ContentType = type, BranchId = Guid.CreateVersion7() }), Ct);
        var unreadable = await trigger.OpenAsync(Context(new() { ["State"] = "Approved", ["Target"] = entry.ToString(), ["ContentType"] = type }, subject, runAs: await StoreUserAsync()), Ct);
        var noSuchUser = await trigger.OpenAsync(Context(new() { ["State"] = "Approved", ["Target"] = entry.ToString(), ["ContentType"] = type }, subject, runAs: Guid.NewGuid()), Ct);
        var readable = await trigger.OpenAsync(Context(new() { ["State"] = "Approved", ["Target"] = entry.ToString(), ["ContentType"] = type }, subject), Ct);

        foreach (var refused in new[] { missing, notAnId, wrongType, otherBranch, unreadable, noSuchUser })
        {
            refused.Problem.Should().Be(EntryStateWaitTrigger.NotAnEntry);
        }

        readable.Problem.Should().BeNull("the same step on an entry that is there, of that type, and readable can wait");
    }

    /// <summary>
    /// A run that acts as a person who may read the target can wait on it. With the refusal above, which
    /// is for a stored user who holds no right on the type, this is what shows the read right is asked.
    /// </summary>
    [Fact]
    public async Task A_run_that_acts_as_a_person_who_can_read_the_target_can_wait_on_it()
    {
        var (type, entry) = await StoreTicketAsync();
        var reader = await StoreUserAsync(SystemRoles.SuperAdminRoleId);
        using var scope = fixture.Services.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<EntryStateWaitTrigger>(scope.ServiceProvider);
        var subject = new Content { Id = Guid.NewGuid(), ContentType = type };

        var target = await trigger.OpenAsync(
            Context(new() { ["State"] = "Approved", ["Target"] = entry.ToString(), ["ContentType"] = type }, subject, runAs: reader), Ct);

        target.Problem.Should().BeNull();
        target.Key.Should().Be(entry.ToString("N"));
    }

    /// <summary>A stored user with the roles given, none by default, so one who holds no right on any type.</summary>
    private async Task<Guid> StoreUserAsync(params Guid[] roleIds)
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Store(new User { Id = id, Username = $"wait-{id:n}", Email = $"wait-{id:n}@example.com", RoleIds = [.. roleIds] });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    [Fact]
    public void Saving_a_wait_on_another_entry_needs_the_read_right_on_its_type_and_on_the_subject_does_not()
    {
        var another = WaitWorkflow(StateWait("Approved"));
        another.Actions[0].Parameters["Target"] = Guid.NewGuid().ToString();
        another.Actions[0].Parameters["ContentType"] = "ticket";

        WorkflowSaveRights.Needs(another).Should().ContainSingle(n => n.Type == "ticket" && n.Action == "read");
        WorkflowSaveRights.Needs(WaitWorkflow(StateWait("Approved"))).Should().BeEmpty();
    }

    private static WorkflowContext Context(Dictionary<string, string> parameters, Content subject, Guid? runAs = null) => new()
    {
        Parameters = parameters,
        Content = subject,
        TriggerEvent = WorkflowEvents.Published,
        RunAs = runAs,
    };

    /// <summary>A run parked on the entry reaching the state, as the runner leaves one: the Wait step with its parameters and wait.</summary>
    private static WorkflowRun WaitingOn(Guid entry, string type, string state)
    {
        var run = NewParkedRun(key: entry.ToString("N"), expect: state);
        run.ContentId = entry;
        run.ContentType = type;
        run.Actions[0].Parameters = StateWait(state);
        run.Actions[0].Capture = ["result"];
        return run;
    }

    private static WorkflowRun NewParkedRun(string kind = "EntryState", string? key = null, Guid? workflowId = null, string? expect = null)
    {
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId ?? Guid.NewGuid(),
            WorkflowName = "Parked",
            ContentId = Guid.NewGuid(),
            ContentType = "article",
            TriggerEvent = WorkflowEvents.Published,
            TriggeringEventSequence = 1,
            Actions =
            [
                new WorkflowActionAttempt
                {
                    Ordinal = 0,
                    ActionType = "Wait",
                    IdempotencyKey = Guid.NewGuid().ToString("N"),
                    Status = AttemptStatus.Parked,
                    Attempts = 1,
                    Wait = new WorkflowWait
                    {
                        Kind = kind,
                        Key = key ?? Guid.NewGuid().ToString("N"),
                        Expect = expect,
                        Description = "something to happen",
                        Deadline = DateTimeOffset.UtcNow.AddHours(2),
                        ParkedAt = DateTimeOffset.UtcNow,
                    },
                },
            ],
        };
        run.Recompute();
        return run;
    }

    private async Task<WorkflowRun> SeedParkedAsync(
        string kind = "EntryState", string? key = null, Guid? workflowId = null, string? tenant = null, string? expect = null)
    {
        var run = NewParkedRun(kind, key, workflowId, expect);
        await using var session = tenant is null ? _harness.Store.LightweightSession() : _harness.Store.LightweightSession(tenant);
        session.Store(run);
        await session.SaveChangesAsync(Ct);
        return run;
    }

    private async Task SetStateAsync(Guid entry, string state)
    {
        await using var session = _harness.Store.LightweightSession();
        var content = (await session.LoadAsync<Content>(entry, Ct))!;
        content.LifecycleState = state;
        session.Store(content);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>Queues a run of a stored workflow of a Wait step and then the counting step, as an event does.</summary>
    private async Task<WorkflowRun> QueueAsync(string type, Guid entry, Dictionary<string, string> wait, WorkflowFailurePolicy? onFailure = null)
    {
        var workflowId = await _harness.StoreWorkflowAsync(w =>
        {
            w.TriggerContentType = type;
            w.Actions =
            [
                new WorkflowAction { Type = "Wait", Parameters = wait, OnFailure = onFailure },
                new WorkflowAction { Type = WorkflowStopHarness.Counting },
            ];
        });

        using var scope = fixture.Services.CreateScope();
        var content = (await scope.ServiceProvider.GetRequiredService<IDocumentSession>().LoadAsync<Content>(entry, Ct))!;
        await scope.ServiceProvider.GetRequiredService<IWorkflowRunQueue>()
            .EnqueueAsync(content, WorkflowEvents.Published, Random.Shared.NextInt64(1, long.MaxValue), Ct);

        return (await _harness.RunsOfAsync(workflowId)).Single();
    }

    // The drain of the harness stops once none of the test's runs is due.
    private async Task<bool> AnyDueAsync(Guid runId)
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>()
            .Where(WorkflowExecutors.DueFor(WorkflowExecutors.BuiltIn, DateTimeOffset.UtcNow))
            .Where(r => r.Id == runId)
            .AnyAsync(Ct);
    }

    private async Task<int> ParkedCountAsync()
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked, Ct);
    }

    private static Dictionary<string, string> StateWait(string state) => new()
    {
        ["Until"] = "EntryState", ["State"] = state, ["Timeout"] = "2h",
    };

    private static WorkflowDefinition WaitWorkflow(Dictionary<string, string> parameters) => new()
    {
        Name = $"wait-{Guid.NewGuid():N}"[..20],
        TriggerContentType = "ticket",
        TriggerEvent = WorkflowEvents.Created,
        Actions = [new WorkflowAction { Type = "Wait", Parameters = parameters }],
    };

    private async Task<List<string>> ErrorsAsync(WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(workflow, Ct);
        return [.. result.Errors.Select(e => $"{e.Field}: {e.Message}")];
    }

    /// <summary>A run of the Wait step and then the counting step, on the entry.</summary>
    private async Task<WorkflowRun> SeedAsync(Guid entry, string type, Dictionary<string, string> wait)
    {
        var step = WorkflowStopHarness.Waiting("Wait", due: true);
        step.Parameters = wait;
        step.Capture = ["result"];

        return await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [step, WorkflowStopHarness.Waiting(due: true)], shape: r => r.ContentType = type);
    }

    /// <summary>Moves the stored deadline of the run's parked step into the past.</summary>
    private async Task ExpireAsync(Guid runId)
    {
        await using var session = _harness.Store.LightweightSession();
        var run = await session.LoadAsync<WorkflowRun>(runId, Ct);
        var wait = run!.Actions.Single(a => a.Status == AttemptStatus.Parked).Wait!;

        wait.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
        run.Recompute();
        session.Update(run);
        await session.SaveChangesAsync(Ct);
    }

    private async Task TransitionAsync(Guid entry, string transition)
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var content = (await session.LoadAsync<Content>(entry, Ct))!;

        var result = await scope.ServiceProvider.GetRequiredService<IContentTransitioner>().TransitionAsync(
            content, transition, ContentTransitionActor.ForSystem("test"),
            new ContentTransitionOptions { SkipPermissionChecks = true }, Ct);

        result.Outcome.Should().Be(ContentTransitionOutcome.Transitioned, result.Errors.FirstOrDefault());
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("The condition was not met within 45 seconds.");
            await Task.Delay(100, Ct);
        }
    }

    /// <summary>A type with Approve from Waiting to Approved, and one entry made through the create path so it has a stream.</summary>
    private async Task<(string Type, Guid Id)> StoreTicketAsync()
    {
        var type = "ticket-" + Guid.NewGuid().ToString("n")[..10];
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields = [new FieldDefinition { Name = "Name", DisplayName = "Name", Type = "string" }],
            Lifecycle = new LifecycleDefinition
            {
                States = ["Waiting", "Approved", "Rejected"],
                InitialState = "Waiting",
                Transitions =
                [
                    new StateTransition { Name = "Approve", From = "Waiting", To = "Approved" },
                    new StateTransition { Name = "Reject", From = "Waiting", To = "Rejected" },
                ],
            },
        });
        await session.SaveChangesAsync(Ct);

        var created = await scope.ServiceProvider.GetRequiredService<IContentCreator>().StageAsync(
            new ContentCreateRequest { ContentType = type, Data = new() { ["Name"] = "A ticket" } },
            Guid.NewGuid(), batch: null, Ct);
        await session.SaveChangesAsync(Ct);
        return (type, created.Id);
    }

    private sealed class TestModule(string name) : IBarakoModule
    {
        public string Name { get; } = name;
        public string Version => "1.0.0";
        public void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }
    }

    /// <summary>A trigger that reads the truth and cannot read it for one expected value.</summary>
    private sealed class FlakyTrigger : IWorkflowWaitTrigger
    {
        public const string Throws = "boom";

        public string Kind => "ignored, the registry names it";

        public bool ChecksCurrentState => true;

        public Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct) =>
            Task.FromResult(WorkflowWaitTarget.Refused("Not used."));

        public Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct) =>
            wait.Expect == Throws ? throw new InvalidOperationException("The source is down.") : Task.FromResult(true);
    }

    /// <summary>A wait trigger written the way a module would: opens on a named gate.</summary>
    private sealed class GateTrigger : IWorkflowWaitTrigger
    {
        private static readonly ConcurrentDictionary<string, bool> Opened = new();

        public static void Open(string gate) => Opened[gate] = true;

        public string Kind => "ignored, the registry names it";

        public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> parameters) =>
            parameters.ContainsKey("Gate") ? [] : ["Gate is required when Until is Test.Gate."];

        public Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct) =>
            Task.FromResult(context.Parameters.TryGetValue("Gate", out var gate)
                ? WorkflowWaitTarget.Of(gate, $"the gate '{gate}' to open")
                : WorkflowWaitTarget.Refused("Gate is required."));

        public Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct) =>
            Task.FromResult(Opened.ContainsKey(wait.Key));
    }
}
