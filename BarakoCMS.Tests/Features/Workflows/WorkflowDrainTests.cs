using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// The drain: the runs of one named tenant, run in process until none is due, without the hosted loop.
/// </summary>
/// <remarks>
/// Every test seeds tenants of its own and drives the runners itself with the fixture's hosted runner stopped, so
/// what a run looks like afterwards is not a race with it. Runs are counted in the action
/// (<see cref="DrainProbeAction"/>), since a run record reads one attempt whether an action ran once or twice. Nothing
/// here reads the clock: a limit is reached by a count, a deadline of nothing, or a token the test cancels from
/// inside an attempt.
/// </remarks>
[Collection("Integration1")]
public class WorkflowDrainTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private readonly WorkflowStopHarness _harness = new(fixture);
    private readonly List<string> _tenants = [];
    private readonly List<string> _hooks = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var hook in _hooks)
        {
            DrainProbeAction.Hooks.TryRemove(hook, out _);
        }

        foreach (var tenant in _tenants)
        {
            await using var session = Store.LightweightSession(tenant);
            session.DeleteWhere<WorkflowRun>(_ => true);
            session.DeleteWhere<Content>(_ => true);
            session.DeleteWhere<ContentTypeDefinition>(_ => true);
            await session.SaveChangesAsync();
        }
    }

    private string Scratch() => Track(ScratchTenants.NewSlug());

    private string Real() => Track($"drain-{Guid.NewGuid():N}"[..22]);

    private string Track(string tenant)
    {
        _tenants.Add(tenant);
        return tenant;
    }

    private void Hook(Guid runId, Func<CancellationToken, Task> hook)
    {
        _hooks.Add(runId.ToString());
        DrainProbeAction.Hooks[runId.ToString()] = hook;
    }

    private async Task<Guid> EntryAsync(string tenant, string type = "article")
    {
        var id = Guid.NewGuid();

        await using var session = Store.LightweightSession(tenant);
        session.Store(new Content { Id = id, ContentType = type, Status = ContentStatus.Published, Data = new Dictionary<string, object>() });
        await session.SaveChangesAsync(Ct);

        return id;
    }

    private static WorkflowActionAttempt Probe(string mode = "ok") => new()
    {
        ActionType = DrainProbeAction.ActionType,
        Parameters = new() { ["Mode"] = mode },
    };

    private static WorkflowActionAttempt ParkedOn(string actionType, string kind, string key, DateTimeOffset deadline) => new()
    {
        ActionType = actionType,
        Status = AttemptStatus.Parked,
        Wait = new WorkflowWait { Kind = kind, Key = key, Description = $"a {kind} that nothing answers", Deadline = deadline },
    };

    private Task<WorkflowRun> SeedWithAsync(
        string tenant, Guid entry, DateTimeOffset? createdAt, Action<WorkflowRun>? shape, params WorkflowActionAttempt[] steps) =>
        _harness.SeedRunAsync(Guid.NewGuid(), entry, steps, createdAt: createdAt, shape: shape, tenant: tenant);

    private Task<WorkflowRun> SeedAsync(string tenant, Guid entry, params WorkflowActionAttempt[] steps) =>
        SeedWithAsync(tenant, entry, null, null, steps);

    private async Task<WorkflowRun> LoadAsync(string tenant, Guid runId)
    {
        await using var session = Store.QuerySession(tenant);
        var run = await session.LoadAsync<WorkflowRun>(runId, Ct);

        run.Should().NotBeNull();
        return run!;
    }

    private static int TimesRun(WorkflowRun run, int step = 0) => DrainProbeAction.TimesRun(run.Actions[step].IdempotencyKey);

    /// <summary>Limits a slow machine cannot reach by the clock: the most time a drain may ask for, and the default attempts.</summary>
    private static WorkflowDrainLimits Roomy => new() { Deadline = WorkflowDrainLimits.DeadlineCeiling };

    private async Task<WorkflowDrainResult> DrainAsync(string tenant, WorkflowDrainLimits? limits = null) =>
        await _harness.NewRunner().DrainAsync(tenant, limits ?? Roomy, Ct);

    [Fact]
    public async Task A_queued_run_of_a_scratch_tenant_is_run_by_the_drain_and_the_loop_never_takes_it()
    {
        var tenant = Scratch();
        var entry = await EntryAsync(tenant);
        WorkflowRun run = null!;
        WorkflowDrainResult result = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(tenant, entry, Probe());

            await RunnerDrain.DrainAsync(fixture.Services, Ct);
            (await LoadAsync(tenant, run.Id)).Status.Should().Be(RunStatus.Pending, "the loop does not list a scratch tenant");
            TimesRun(run).Should().Be(0);

            result = await DrainAsync(tenant);
        });

        (await LoadAsync(tenant, run.Id)).Status.Should().Be(RunStatus.Succeeded);
        TimesRun(run).Should().Be(1);
        result.Stopped.Should().Be(DrainStop.Idle);
        result.Attempts.Should().Be(1);
        result.Tenant.Should().Be(tenant);
        result.Completed.Should().ContainSingle().Which.Should().Be(new DrainedRun(run.Id, RunStatus.Succeeded, 1));
        result.Failed.Should().BeEmpty();
        result.Parked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_step_is_retried_at_once_and_stops_at_the_cap_on_its_attempts()
    {
        var tenant = Scratch();
        var entry = await EntryAsync(tenant);
        WorkflowRun run = null!;
        WorkflowDrainResult result = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(tenant, entry, Probe("fail"));
            result = await DrainAsync(tenant);
        });

        var done = await LoadAsync(tenant, run.Id);
        TimesRun(run).Should().Be(WorkflowRetryPolicy.MaxAttempts, "each retry came due at once, and the step's cap ended them");
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        done.Actions[0].Attempts.Should().Be(WorkflowRetryPolicy.MaxAttempts);
        done.Status.Should().Be(RunStatus.Failed);
        result.Stopped.Should().Be(DrainStop.Idle);
        result.Attempts.Should().Be(WorkflowRetryPolicy.MaxAttempts);
        result.Failed.Should().ContainSingle().Which.Attempts.Should().Be(WorkflowRetryPolicy.MaxAttempts);
        result.Completed.Should().BeEmpty();
    }

    [Fact]
    public async Task The_cap_on_attempts_stops_the_drain_and_says_so_and_a_cap_that_is_just_met_does_not()
    {
        var tenant = Scratch();
        var entry = await EntryAsync(tenant);
        var limits = new WorkflowDrainLimits { MaxAttempts = 2, Deadline = WorkflowDrainLimits.DeadlineCeiling };
        WorkflowRun run = null!;
        WorkflowDrainResult first = null!;
        WorkflowDrainResult second = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(tenant, entry, Probe(), Probe(), Probe(), Probe());
            first = await DrainAsync(tenant, limits);
            second = await DrainAsync(tenant, limits);
        });

        first.Stopped.Should().Be(DrainStop.AttemptCap, "two steps were left when the cap was reached");
        first.Attempts.Should().Be(2);
        first.MaxAttempts.Should().Be(2);
        first.Why.Should().Contain("2");
        first.Unfinished.Should().ContainSingle().Which.RunId.Should().Be(run.Id);
        first.Completed.Should().BeEmpty();

        second.Stopped.Should().Be(DrainStop.Idle, "the cap was met by the last two steps, with nothing left behind it");
        second.Attempts.Should().Be(2);
        second.Completed.Should().ContainSingle().Which.RunId.Should().Be(run.Id);
        for (var step = 0; step < 4; step++)
        {
            TimesRun(run, step).Should().Be(1, $"step {step} ran once across the two drains");
        }
    }

    [Fact]
    public async Task A_workflow_that_keeps_queueing_runs_is_stopped_by_the_cap_on_attempts()
    {
        var tenant = Scratch();
        var entry = await EntryAsync(tenant);
        var made = new List<WorkflowRun>();
        WorkflowDrainResult result = null!;

        async Task QueueAnotherAsync()
        {
            var next = await SeedAsync(tenant, entry, Probe());
            made.Add(next);
            Hook(next.Id, _ => QueueAnotherAsync());
        }

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await QueueAnotherAsync();
            result = await DrainAsync(tenant, new WorkflowDrainLimits { MaxAttempts = 6, Deadline = WorkflowDrainLimits.DeadlineCeiling });
        });

        result.Stopped.Should().Be(DrainStop.AttemptCap);
        result.Attempts.Should().Be(6);
        result.Completed.Should().HaveCount(6);
        made.Should().HaveCount(7, "every attempt queued one more run, and the seventh was left waiting");
        (await LoadAsync(tenant, made[^1].Id)).Status.Should().Be(RunStatus.Pending);
        TimesRun(made[^1]).Should().Be(0);
    }

    [Fact]
    public async Task A_deadline_of_nothing_stops_the_drain_before_its_first_attempt_and_says_so()
    {
        var tenant = Scratch();
        var entry = await EntryAsync(tenant);
        WorkflowRun run = null!;
        WorkflowDrainResult result = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(tenant, entry, Probe());
            result = await DrainAsync(tenant, new WorkflowDrainLimits { Deadline = TimeSpan.Zero });
        });

        result.Stopped.Should().Be(DrainStop.Deadline);
        result.Deadline.Should().Be(TimeSpan.Zero);
        result.Attempts.Should().Be(0);
        result.Why.Should().Contain("deadline");
        result.Runs.Should().BeEmpty();
        TimesRun(run).Should().Be(0);
        (await LoadAsync(tenant, run.Id)).Status.Should().Be(RunStatus.Pending);
    }

    [Fact]
    public async Task A_parked_wait_a_decision_and_a_callback_are_left_parked_and_listed_with_what_each_waits_for()
    {
        var tenant = Scratch();
        var type = "ticket-" + Guid.NewGuid().ToString("n")[..10];
        await using (var session = Store.LightweightSession(tenant))
        {
            session.Store(new ContentTypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = type,
                DisplayName = type,
                Fields = [new FieldDefinition { Name = "Name", DisplayName = "Name", Type = "string" }],
                Lifecycle = new LifecycleDefinition
                {
                    States = ["Waiting", "Approved"],
                    InitialState = "Waiting",
                    Transitions = [new StateTransition { Name = "Approve", From = "Waiting", To = "Approved" }],
                },
            });
            await session.SaveChangesAsync(Ct);
        }

        var entry = await EntryAsync(tenant, type);
        var wait = new WorkflowActionAttempt
        {
            ActionType = "Wait",
            Parameters = new() { ["Until"] = EntryStateWaitTrigger.KindName, ["State"] = "Approved", ["Timeout"] = "2h" },
        };
        var later = DateTimeOffset.UtcNow.AddHours(3);
        WorkflowRun waiting = null!, deciding = null!, calling = null!;
        WorkflowDrainResult result = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            waiting = await SeedWithAsync(tenant, entry, null, r => r.ContentType = type, wait, Probe());
            deciding = await SeedAsync(tenant, entry, ParkedOn("Decision", "Decision", "decision-key", later), Probe());
            calling = await SeedAsync(tenant, entry, ParkedOn("Request", WorkflowWait.CallbackKind, "callback-key", later), Probe());
            result = await DrainAsync(tenant);
        });

        result.Stopped.Should().Be(DrainStop.Idle);
        result.Attempts.Should().Be(1, "only the Wait step was claimed: the other two were already parked");
        result.Parked.Should().HaveCount(3);

        var parkedWait = result.Parked.Single(p => p.RunId == waiting.Id);
        parkedWait.Kind.Should().Be(ParkedAs.Wait);
        parkedWait.WaitKind.Should().Be(EntryStateWaitTrigger.KindName);
        parkedWait.Step.Should().Be(0);
        parkedWait.Key.Should().Be(EntryStateWaitTrigger.KeyOf(entry));

        var parkedDecision = result.Parked.Single(p => p.RunId == deciding.Id);
        parkedDecision.Kind.Should().Be(ParkedAs.Decision);
        parkedDecision.Key.Should().Be("decision-key");
        parkedDecision.Deadline.Should().Be(later);

        result.Parked.Single(p => p.RunId == calling.Id).Kind.Should().Be(ParkedAs.Callback);

        (await LoadAsync(tenant, waiting.Id)).Status.Should().Be(RunStatus.Parked);
        TimesRun(waiting, 1).Should().Be(0, "nothing after a parked step runs, and the drain moves no time");
        result.Runs.Should().ContainSingle(r => r.RunId == waiting.Id).Which.Status.Should().Be(RunStatus.Parked);
        result.Unfinished.Should().BeEmpty("a parked run is listed as parked");
    }

    [Fact]
    public async Task A_parked_wait_past_its_deadline_is_taken_as_the_loop_takes_it_and_ends_by_its_timeout()
    {
        var tenant = Scratch();
        var entry = await EntryAsync(tenant);
        var expired = ParkedOn("Wait", EntryStateWaitTrigger.KindName, EntryStateWaitTrigger.KeyOf(entry), DateTimeOffset.UtcNow.AddMinutes(-1));
        expired.Wait!.Expect = "Approved";
        expired.Parameters = new() { ["Until"] = EntryStateWaitTrigger.KindName, ["State"] = "Approved", ["Timeout"] = "2h" };
        WorkflowRun run = null!;
        WorkflowDrainResult result = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(tenant, entry, expired);
            result = await DrainAsync(tenant);
        });

        var done = await LoadAsync(tenant, run.Id);
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed, "a Wait with no OnTimeout fails when its deadline passes");
        result.Attempts.Should().Be(1);
        result.Parked.Should().BeEmpty();
        result.Failed.Should().ContainSingle().Which.RunId.Should().Be(run.Id);
    }

    [Fact]
    public async Task Cancelling_ends_the_drain_with_the_attempt_in_flight_released_and_a_second_drain_finishes_the_work()
    {
        var tenant = Scratch();
        var entry = await EntryAsync(tenant);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        WorkflowRun first = null!, second = null!;
        WorkflowDrainResult cut = null!, finished = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            first = await SeedWithAsync(tenant, entry, DateTimeOffset.UtcNow.AddMinutes(-5), null, Probe());
            second = await SeedAsync(tenant, entry, Probe());
            Hook(first.Id, token =>
            {
                cancel.Cancel();
                return Task.Delay(Timeout.Infinite, token);
            });

            cut = await _harness.NewRunner().DrainAsync(tenant, Roomy, cancel.Token);

            var released = await LoadAsync(tenant, first.Id);
            released.Actions[0].Status.Should().Be(AttemptStatus.Running, "the attempt was cut short, not recorded as a result");
            released.Actions[0].LeaseExpiresAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow, "its lease was ended, so nothing waits five minutes for it");
            (await LoadAsync(tenant, second.Id)).Status.Should().Be(RunStatus.Pending);
            TimesRun(second).Should().Be(0);

            DrainProbeAction.Hooks.TryRemove(first.Id.ToString(), out _);
            finished = await DrainAsync(tenant);
        });

        cut.Stopped.Should().Be(DrainStop.Cancelled);
        cut.Attempts.Should().Be(1);
        cut.Completed.Should().BeEmpty();

        finished.Stopped.Should().Be(DrainStop.Idle);
        finished.Completed.Select(r => r.RunId).Should().BeEquivalentTo([first.Id, second.Id]);
        var taken = await LoadAsync(tenant, first.Id);
        taken.Status.Should().Be(RunStatus.Succeeded);
        taken.Actions[0].Takeovers.Should().Be(1, "the interrupted try was taken over once");
        TimesRun(first).Should().Be(2, "the cut try and its retry");
        TimesRun(second).Should().Be(1);
    }

    [Fact]
    public async Task A_token_cancelled_before_the_drain_starts_ends_it_with_no_attempt()
    {
        var tenant = Scratch();
        var entry = await EntryAsync(tenant);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        WorkflowRun run = null!;
        WorkflowDrainResult result = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(tenant, entry, Probe());
            result = await _harness.NewRunner().DrainAsync(tenant, Roomy, cancelled.Token);
        });

        result.Stopped.Should().Be(DrainStop.Cancelled);
        result.Attempts.Should().Be(0);
        TimesRun(run).Should().Be(0);
    }

    [Fact]
    public async Task The_drain_and_the_loop_on_one_real_tenant_run_each_attempt_once()
    {
        var tenant = Real();
        var entry = await EntryAsync(tenant);
        var runs = new List<WorkflowRun>();
        WorkflowDrainResult one = null!, two = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            for (var i = 0; i < 12; i++)
            {
                runs.Add(await SeedAsync(tenant, entry, Probe()));
            }

            var results = await Task.WhenAll(
                Task.Run(() => DrainAsync(tenant), Ct),
                Task.Run(() => DrainAsync(tenant), Ct),
                Task.Run(async () =>
                {
                    await RunnerDrain.DrainAsync(fixture.Services, Ct);
                    return (WorkflowDrainResult)null!;
                }, Ct));
            one = results[0];
            two = results[1];
        });

        runs.Should().HaveCount(12);
        foreach (var run in runs)
        {
            (await LoadAsync(tenant, run.Id)).Status.Should().Be(RunStatus.Succeeded);
            TimesRun(run).Should().Be(1, "an attempt two workers both ran is a message sent twice");
        }

        (one.Attempts + two.Attempts).Should().BeLessThanOrEqualTo(12, "no attempt was claimed by two workers");
    }

    [Fact]
    public async Task A_run_the_drain_holds_under_its_lease_is_not_taken_by_the_loop_and_the_drain_does_not_rerun_what_the_loop_finished()
    {
        var tenant = Real();
        var entry = await EntryAsync(tenant);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkflowRun held = null!, other = null!, another = null!;
        WorkflowDrainResult result = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            held = await SeedWithAsync(tenant, entry, DateTimeOffset.UtcNow.AddMinutes(-5), null, Probe());
            other = await SeedAsync(tenant, entry, Probe());
            another = await SeedAsync(tenant, entry, Probe());
            Hook(held.Id, async _ =>
            {
                started.TrySetResult();
                await release.Task;
            });

            var draining = Task.Run(() => DrainAsync(tenant), Ct);
            await started.Task.WaitAsync(TimeSpan.FromMinutes(1), Ct);

            await RunnerDrain.DrainAsync(fixture.Services, Ct);

            (await LoadAsync(tenant, other.Id)).Status.Should().Be(RunStatus.Succeeded, "the loop ran what the drain was not holding");
            (await LoadAsync(tenant, another.Id)).Status.Should().Be(RunStatus.Succeeded);
            var running = await LoadAsync(tenant, held.Id);
            running.Actions[0].Status.Should().Be(AttemptStatus.Running, "the loop left the attempt to the lease holder");
            TimesRun(held).Should().Be(1);

            release.SetResult();
            result = await draining;
        });

        (await LoadAsync(tenant, held.Id)).Status.Should().Be(RunStatus.Succeeded);
        result.Attempts.Should().Be(1, "the other two had been run by the loop before the drain looked again");
        result.Completed.Should().ContainSingle().Which.RunId.Should().Be(held.Id);
        foreach (var run in new[] { held, other, another })
        {
            TimesRun(run).Should().Be(1);
        }
    }

    [Fact]
    public async Task A_run_another_worker_holds_is_passed_over_and_reported_unfinished()
    {
        var tenant = Scratch();
        var entry = await EntryAsync(tenant);
        var elsewhere = Probe();
        elsewhere.Status = AttemptStatus.Running;
        elsewhere.LeasedBy = WorkflowStopHarness.OtherNode;
        elsewhere.LeaseExpiresAt = DateTimeOffset.UtcNow.AddHours(1);
        WorkflowRun held = null!, free = null!;
        WorkflowDrainResult result = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            held = await SeedWithAsync(tenant, entry, DateTimeOffset.UtcNow.AddMinutes(-5), null, elsewhere);
            free = await SeedAsync(tenant, entry, Probe());
            result = await DrainAsync(tenant);
        });

        result.Stopped.Should().Be(DrainStop.Idle, "the drain does not wait for another worker's lease");
        result.Attempts.Should().Be(1);
        result.Completed.Should().ContainSingle().Which.RunId.Should().Be(free.Id);
        result.Unfinished.Should().ContainSingle().Which.Should().Be(new DrainedRun(held.Id, RunStatus.Running, 0));
        TimesRun(held).Should().Be(0);
    }

    [Fact]
    public async Task Draining_one_tenant_leaves_the_due_runs_of_every_other_tenant_untouched()
    {
        var drained = Scratch();
        var otherScratch = Scratch();
        var real = Real();
        var runs = new Dictionary<string, WorkflowRun>();
        WorkflowDrainResult result = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            foreach (var tenant in new[] { drained, otherScratch, real })
            {
                runs[tenant] = await SeedAsync(tenant, await EntryAsync(tenant), Probe());
            }

            result = await DrainAsync(drained);
        });

        runs.Should().HaveCount(3);
        result.Completed.Should().ContainSingle().Which.RunId.Should().Be(runs[drained].Id);
        TimesRun(runs[drained]).Should().Be(1);
        foreach (var tenant in new[] { otherScratch, real })
        {
            TimesRun(runs[tenant]).Should().Be(0, $"{tenant} was not named");
            (await LoadAsync(tenant, runs[tenant].Id)).Status.Should().Be(RunStatus.Pending);
        }
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(501, 20)]
    [InlineData(5, -1)]
    [InlineData(5, 301)]
    public async Task Limits_outside_their_range_are_refused_before_anything_is_read(int attempts, int seconds)
    {
        var limits = new WorkflowDrainLimits { MaxAttempts = attempts, Deadline = TimeSpan.FromSeconds(seconds) };

        var drain = () => _harness.NewRunner().DrainAsync(ScratchTenants.NewSlug(), limits, Ct);

        await drain.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task The_defaults_are_named_and_a_tenant_has_to_be_named()
    {
        WorkflowDrainLimits.DefaultMaxAttempts.Should().Be(50);
        WorkflowDrainLimits.DefaultDeadline.Should().Be(TimeSpan.FromSeconds(20));
        new WorkflowDrainLimits().MaxAttempts.Should().Be(WorkflowDrainLimits.DefaultMaxAttempts);
        new WorkflowDrainLimits().Deadline.Should().Be(WorkflowDrainLimits.DefaultDeadline);

        var drain = () => _harness.NewRunner().DrainAsync(" ", null, Ct);

        await drain.Should().ThrowAsync<ArgumentException>();
    }
}
