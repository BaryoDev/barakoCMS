using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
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

    [Fact]
    public async Task A_deadline_with_no_onTimeout_fails_the_step_with_the_timeout_as_the_reason()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, StateWait("Approved"));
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
        done.Actions[1].Status.Should().Be(AttemptStatus.Skipped, "a failed step halts the steps after it, as any step does");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(0);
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

                await Task.WhenAll(
                    Task.Run(() => waits.ResumeAsync(run.Id, WorkflowResume.ConditionMet, w => w.ResumedBy is null, Ct), Ct),
                    Task.Run(() => runner.RunOnceAsync(Ct), Ct));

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

            resumed = await Task.WhenAll(
                Task.Run(() => first.ResumeAsync(run.Id, WorkflowResume.ConditionMet, w => w.ResumedBy is null, Ct), Ct),
                Task.Run(() => second.ResumeAsync(run.Id, WorkflowResume.ConditionMet, w => w.ResumedBy is null, Ct), Ct));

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

            var (a, b) = (_harness.NewRunner(), _harness.NewRunner());
            await Task.WhenAll(Task.Run(() => a.RunOnceAsync(Ct), Ct), Task.Run(() => b.RunOnceAsync(Ct), Ct));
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

        await runner.RunOnceAsync(Ct);
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "not due, so a restart leaves it alone");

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
    }

    [Fact]
    public async Task A_signal_from_before_the_wait_began_does_not_resume_it()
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
            woken.Should().Be(0, "an event older than the wait is history, as a rebuild of the projection replays it");

            var wrongState = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
                .SignalAsync(EntryStateWaitTrigger.KindName, entry.ToString("N"), "Rejected", DateTimeOffset.UtcNow.AddSeconds(1), Ct);
            wrongState.Should().Be(0, "the wait is for another state");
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
    public async Task The_most_waiting_runs_a_tenant_may_have_is_enforced_when_a_run_parks()
    {
        var (type, entry) = await StoreTicketAsync();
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
        });

        var all = new[] { await _harness.LoadRunAsync(first.Id), await _harness.LoadRunAsync(second.Id) };
        all.Count(r => r.Status == RunStatus.Parked).Should().Be(1, "one of the two fits under the bound");

        var refused = all.Single(r => r.Status != RunStatus.Parked).Actions[0];
        refused.Status.Should().Be(AttemptStatus.Failed);
        refused.Error.Should().Contain("runs waiting");
        refused.Retryable.Should().BeFalse();
        refused.Wait.Should().BeNull("a refused park stores no wait");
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
        var gate = $"gate-{Guid.NewGuid():N}";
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
        var gate = $"gate-{Guid.NewGuid():N}";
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
        run.Status.Should().Be(RunStatus.Pending, "an earlier step still has to run");

        run.Actions[0].Status = AttemptStatus.Succeeded;
        run.Actions[0].CompletedAt = DateTimeOffset.UtcNow;
        run.Recompute();
        run.Status.Should().Be(RunStatus.Parked);
        run.ParkedKey.Should().Be("k");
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
