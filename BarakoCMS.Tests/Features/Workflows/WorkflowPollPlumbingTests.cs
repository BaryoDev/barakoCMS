using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1203, slice 4a: a parked wait can poll. The runner resumes it for a poll that has come due, asks the
/// trigger through <c>PollAsync</c>, and parks it again, once per tick across hosts, without counting an attempt.
/// </summary>
/// <remarks>
/// The poller is a trigger a module could write, scripted by gate so each test says what its polls answer and
/// how many were made. The hosted runner is stopped while a test runs and the runner of the test drives the run.
/// Time is moved on the stored run: the shortest interval is a minute, so a poll is made due by taking ten
/// minutes off its next poll, which leaves the deadline where it was.
/// </remarks>
[Collection("Integration2")]
public class WorkflowPollPlumbingTests(IntegrationTestFixture fixture) : IAsyncDisposable
{
    private const string Kind = "Test.Poll";
    private const string ParkerType = "Test.Parker";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Lock HostLock = new();
    private static IntegrationTestFixture? _hostOf;
    private static IServiceProvider? _host;

    private readonly WorkflowStopHarness _harness = new(fixture);
    private WebApplicationFactory<Program>? _scratch;

    public async ValueTask DisposeAsync()
    {
        _scratch?.Dispose();
        await _harness.RemoveSeededAsync();
    }

    // ---- the claim: one poll per tick, across runners and restarts ---------------------------------

    [Fact]
    public async Task A_poll_tick_sends_once_when_two_runners_find_it_due()
    {
        var services = Host();
        var one = RunnerOn(services);
        var two = RunnerOn(services);
        var gates = Enumerable.Range(0, 8).Select(_ => NewGate()).ToList();
        var ids = new List<Guid>();

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            foreach (var gate in gates)
            {
                ids.Add((await SeedAsync(gate)).Id);
            }

            await DrainAsync(one, [.. ids]);
            foreach (var id in ids)
            {
                await MakeDueAsync(id);
            }

            var start = new TaskCompletionSource();
            var both = new[] { one, two }.Select(runner => Task.Run(async () =>
            {
                await start.Task;
                await DrainAsync(runner, [.. ids]);
            }, Ct)).ToArray();

            start.SetResult();
            await Task.WhenAll(both);
        });

        foreach (var (gate, id) in gates.Zip(ids))
        {
            var run = await _harness.LoadRunAsync(id);
            PollTrigger.Script(gate).Calls.Should().Be(1, "the tick is claimed by one of the two runners, as a deadline is");
            run.Status.Should().Be(RunStatus.Parked);
            run.Actions[0].Wait!.Poll!.Count.Should().Be(1);
        }
    }

    [Fact]
    public async Task A_parked_poll_survives_a_host_restart_and_is_polled_by_the_second_host()
    {
        var services = Host();
        var gate = NewGate();
        var first = RunnerOn(services);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(first, run.Id);

            var parked = await _harness.LoadRunAsync(run.Id);
            var wait = parked.Actions[0].Wait!;
            parked.Status.Should().Be(RunStatus.Parked);
            wait.Poll!.EverySeconds.Should().Be(300);
            wait.Poll.NextAt.Should().BeCloseTo(wait.ParkedAt!.Value + TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30),
                "the first poll is one interval after the park, and it is stored on the run");
            parked.NextDueAt.Should().Be(wait.Poll.NextAt, "the next poll is when the runner looks at the run again");
            PollTrigger.Script(gate).Calls.Should().Be(0, "nothing is polled when the step opens");

            // The first host is gone. A second one starts with nothing in memory, and finds the poll due on the run.
            await MakeDueAsync(run.Id);
            await DrainAsync(RunnerOn(services), run.Id);
        });

        var polled = await _harness.LoadRunAsync(run.Id);
        PollTrigger.Script(gate).Calls.Should().Be(1);
        polled.Actions[0].Wait!.Poll!.Count.Should().Be(1);
        polled.Actions[0].Wait!.Poll!.NextAt.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(4), "the next poll is an interval after the end of this one");
        polled.Status.Should().Be(RunStatus.Parked);
    }

    [Fact]
    public void A_poll_that_comes_due_is_not_read_as_a_signal_and_a_signal_still_is()
    {
        var gate = NewGate();
        var wait = new WorkflowWait
        {
            Kind = Kind, Key = gate, Deadline = DateTimeOffset.UtcNow.AddHours(2),
            Poll = new WorkflowWaitPoll { EverySeconds = 300, NextAt = DateTimeOffset.UtcNow.AddMinutes(5) },
        };
        var run = new WorkflowRun { Actions = [new WorkflowActionAttempt { Ordinal = 0, Status = AttemptStatus.Parked, Wait = wait }] };
        run.Recompute();
        var now = DateTimeOffset.UtcNow;

        WorkflowRunner.MarkedBySignal(run, now).Should().BeFalse("its next poll is five minutes away and nothing marked it");

        run.NextDueAt = WorkflowRun.DueAtOnce;
        WorkflowRunner.MarkedBySignal(run, now).Should().BeTrue("a signal marks a run due before its poll and its deadline");

        wait.Poll.NextAt = now.AddSeconds(-1);
        run.Recompute();
        WorkflowRunner.MarkedBySignal(run, now).Should().BeFalse("a poll that has come due is the tick's, not a signal's");
        WorkflowRunner.ClaimReason(wait, now).Should().Be(WorkflowResume.Poll);
        WorkflowRunner.ClaimReason(new WorkflowWait { Deadline = now.AddHours(1) }, now).Should().Be(WorkflowResume.TimedOut, "a wait that does not poll is claimed for its deadline");
    }

    // ---- a tick is not an attempt -----------------------------------------------------------------

    [Fact]
    public async Task After_forty_ticks_the_step_has_one_attempt_and_a_short_history()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        PollTrigger.Script(gate).Answers.Enqueue(WorkflowPollResult.Bad(WorkflowPollOutcome.BadStatus, 503));
        WorkflowRun run = null!;
        DateTimeOffset? parkedAt = null;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            parkedAt = (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ParkedAt;

            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);

            var bad = (await _harness.LoadRunAsync(run.Id)).Actions[0];
            bad.Attempts.Should().Be(1, "a poll that found nothing final is not an attempt");
            bad.Wait!.Poll!.Failures.Should().Be(1);
            bad.Wait.Poll.LastOutcome.Should().Be(WorkflowPollOutcome.BadStatus);
            bad.Wait.Poll.LastHttpStatus.Should().Be(503);
            bad.History.Should().HaveCount(1, "a bad poll leaves no entry of its own, the last one is in the poll state");
            bad.ResponseStatus.Should().Be(503);
            bad.Error.Should().Contain("BadStatus").And.Contain("503");

            for (var tick = 2; tick <= 40; tick++)
            {
                await MakeDueAsync(run.Id);
                await DrainAsync(runner, run.Id);
            }
        });

        var done = await _harness.LoadRunAsync(run.Id);
        var step = done.Actions[0];
        PollTrigger.Script(gate).Calls.Should().Be(40);
        step.Status.Should().Be(AttemptStatus.Parked);
        step.Attempts.Should().Be(1, "forty ticks used none of the five tries a real failure needs");
        step.Takeovers.Should().Be(0);
        step.History.Should().HaveCount(1, "forty ticks left nothing in the history but the park");
        step.Error.Should().BeNull("the last poll was a good one");
        step.Wait!.Poll!.Count.Should().Be(40);
        step.Wait.Poll.Failures.Should().Be(0, "a good poll resets the count of bad ones");
        step.Wait.Poll.LastOutcome.Should().Be(WorkflowPollOutcome.Waiting);
        parkedAt.Should().NotBeNull();
        step.Wait.ParkedAt.Should().Be(parkedAt, "the wait began when it was parked and a tick does not restart it");
        step.Wait.ResumedBy.Should().BeNull("a tick parks the wait open again");
    }

    [Fact]
    public async Task A_node_that_dies_in_a_tick_costs_one_poll_and_not_the_wait()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);

            // The state the claim leaves: resumed by the poll and running under a lease that has lapsed.
            await EditAsync(run.Id, r =>
            {
                var step = r.Actions[0];
                step.Status = AttemptStatus.Running;
                step.LeasedBy = WorkflowStopHarness.OtherNode;
                step.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                step.Wait!.ResumedBy = WorkflowResume.Poll;
                step.Wait.ResumedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
            });

            await DrainAsync(runner, run.Id);
        });

        var after = await _harness.LoadRunAsync(run.Id);
        var step = after.Actions[0];
        PollTrigger.Script(gate).Calls.Should().Be(1, "the poll the dead node lost is made again");
        step.Status.Should().Be(AttemptStatus.Parked, "the wait goes on");
        step.Attempts.Should().Be(2, "the lost try is counted");
        step.Takeovers.Should().Be(1);
        step.History.Should().Contain(e => e.Outcome == AttemptStatus.Unknown);
        step.Wait!.ResumedBy.Should().BeNull();
        step.Wait.Poll!.Count.Should().Be(1);
        after.Status.Should().Be(RunStatus.Parked);
    }

    [Fact]
    public async Task A_tick_cannot_move_the_deadline_or_change_what_the_wait_watches()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        PollTrigger.Script(gate).Mutate = wait =>
        {
            wait.Deadline = wait.Deadline.AddDays(10);
            wait.Key = "somewhere-else";
        };
        WorkflowRun run = null!;
        WorkflowWait before = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            before = (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!;

            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var wait = (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!;
        PollTrigger.Script(gate).Calls.Should().Be(1);
        wait.Deadline.Should().Be(before.Deadline, "a tick cannot extend a wait");
        wait.Key.Should().Be(gate, "signals find the wait by the key it parked on");
    }

    // ---- the bounds ------------------------------------------------------------------------------

    [Theory]
    [InlineData("0.5", "2h", "from 1m to 24h")]
    [InlineData("1500", "30d", "from 1m to 24h")]
    [InlineData("1", "9h", "more than the 500 a wait may make")]
    public async Task A_poll_that_would_pass_the_cap_is_refused_for_a_module_trigger(string everyMinutes, string timeout, string bound)
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate, everyMinutes, timeout);
            await DrainAsync(runner, run.Id);
        });

        var step = (await _harness.LoadRunAsync(run.Id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Failed);
        step.Retryable.Should().BeFalse("the same step asks for the same thing on a retry");
        step.Error.Should().Contain(bound);
        step.Error.Should().NotContain(gate);
        step.Wait.Should().BeNull();
        PollTrigger.Script(gate).Calls.Should().Be(0);
        PollTrigger.Script(gate).IsMetCalls.Should().Be(0, "the step refuses before it asks the trigger whether the wait is met, which only the step's own check does");
    }

    [Theory]
    [InlineData("TooOften", "from 1m to 24h")]
    [InlineData("TooMany", "more than the 500 a wait may make")]
    public async Task The_runner_refuses_a_park_that_polls_too_often_whatever_step_asked_for_it(string mode, string bound)
    {
        var services = Host();
        var key = NewGate();
        var runner = RunnerOn(services);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedParkerAsync(mode, key);
            await DrainAsync(runner, run.Id);
        });

        var step = (await _harness.LoadRunAsync(run.Id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Failed);
        step.Retryable.Should().BeFalse();
        step.Error.Should().Contain(bound);
        step.Wait.Should().BeNull("a step that asked to poll too often is refused before the wait is stored");
    }

    [Theory]
    [InlineData("MovesDeadline", "cannot move the deadline")]
    [InlineData("ChangesInterval", "cannot change how often")]
    [InlineData("ChangesKey", "cannot change what a wait watches")]
    [InlineData("EndsPolling", "cannot end a wait that polls")]
    public async Task A_poll_that_parks_again_cannot_change_the_wait_it_came_due_on(string mode, string refusal)
    {
        var services = Host();
        var key = NewGate();
        var runner = RunnerOn(services);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedParkerAsync(mode, key);
            await DrainAsync(runner, run.Id);
            (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Parked);

            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var step = (await _harness.LoadRunAsync(run.Id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Failed);
        step.Error.Should().Contain(refusal);
    }

    [Fact]
    public async Task The_most_polls_a_wait_may_make_is_500_and_the_last_tick_leaves_the_rest_to_the_deadline()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate, every: "1", timeout: "8h");
            await DrainAsync(runner, run.Id);
            await EditAsync(run.Id, r => r.Actions[0].Wait!.Poll!.Count = WorkflowWaitLimits.MaxPollsPerWait - 1);
            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var wait = (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!;
        wait.Poll!.Count.Should().Be(WorkflowWaitLimits.MaxPollsPerWait);
        wait.Poll.NextAt.Should().BeNull("the 500th poll was the last tick, so no other is due before the deadline");
        (await _harness.LoadRunAsync(run.Id)).NextDueAt.Should().Be(wait.Deadline);
    }

    [Fact]
    public async Task A_polling_run_at_the_tenant_bound_is_not_refused_when_it_re_parks()
    {
        var services = Host();
        var waiting = await ParkedCountAsync();
        var polling = await ParkedPollingCountAsync();
        var settings = new Dictionary<string, string>
        {
            [WorkflowWaitLimits.MaxWaitingRunsKey] = (waiting + 1).ToString(CultureInfo.InvariantCulture),
            [WorkflowWaitLimits.MaxPollingRunsKey] = (polling + 1).ToString(CultureInfo.InvariantCulture),
        };
        var one = RunnerOn(services, settings);
        var two = RunnerOn(services, settings);
        var first = NewGate();
        var second = NewGate();
        PollTrigger.Script(first).Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkflowRun a = null!, b = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            a = await SeedAsync(first);
            await DrainAsync(one, a.Id);
            (await _harness.LoadRunAsync(a.Id)).Status.Should().Be(RunStatus.Parked, "the first run fits under both bounds");
            await MakeDueAsync(a.Id);

            // The first run's poll is out and holds nothing, so a second run takes the place it freed.
            var ticking = TickAsync(one, first);
            await PollTrigger.Script(first).Entered.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            b = await SeedAsync(second);
            await DrainAsync(two, b.Id);
            (await _harness.LoadRunAsync(b.Id)).Status.Should().Be(RunStatus.Parked, "the place was free while the poll was out");

            PollTrigger.Script(first).Release!.SetResult();
            await ticking;
        });

        var again = await _harness.LoadRunAsync(a.Id);
        again.Status.Should().Be(RunStatus.Parked, "a poll that parks again is a run already counted");
        again.Actions[0].Wait!.Poll!.Count.Should().Be(1);
        again.Actions[0].Attempts.Should().Be(1);
        (await ParkedCountAsync()).Should().Be(waiting + 2, "both runs wait now, which is one past the bound the park of a new run checks");
    }

    [Fact]
    public async Task A_tenant_with_its_polling_runs_at_the_bound_does_not_park_another_polling_run()
    {
        var services = Host();
        var polling = await ParkedPollingCountAsync();
        var runner = RunnerOn(services, new() { [WorkflowWaitLimits.MaxPollingRunsKey] = (polling + 1).ToString(CultureInfo.InvariantCulture) });
        WorkflowRun fits = null!, refused = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            fits = await SeedAsync(NewGate());
            refused = await SeedAsync(NewGate());
            await DrainAsync(runner, fits.Id);
            await DrainAsync(runner, refused.Id);
        });

        (await _harness.LoadRunAsync(fits.Id)).Status.Should().Be(RunStatus.Parked);
        var step = (await _harness.LoadRunAsync(refused.Id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Pending, "a refused park is tried again after the usual backoff");
        step.Error.Should().Contain("runs polling");
        step.Wait.Should().BeNull("a refused park stores no wait");
        step.NextAttemptAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public void The_polling_bound_reads_from_configuration_and_defaults_to_twenty()
    {
        WorkflowWaitLimits.MaxPollingRuns(new ConfigurationBuilder().Build()).Should().Be(20);
        WorkflowWaitLimits.MaxPollingRuns(Config("7")).Should().Be(7);
        WorkflowWaitLimits.MaxPollingRuns(Config("1000")).Should().Be(1000);
        WorkflowWaitLimits.MaxPollingRuns(Config("0")).Should().Be(20);
        WorkflowWaitLimits.MaxPollingRuns(Config("1001")).Should().Be(20);
        WorkflowWaitLimits.MinPollInterval.Should().Be(TimeSpan.FromMinutes(1));
        WorkflowWaitLimits.MaxPollInterval.Should().Be(TimeSpan.FromHours(24));
        WorkflowWaitLimits.PollTimeLimit.Should().Be(TimeSpan.FromSeconds(10));
        WorkflowWaitLimits.PollTryTimeLimit.Should().BeLessThan(WorkflowWaitLimits.PollTimeLimit, "the request must time out by itself before the poll is cut off");

        static IConfiguration Config(string value) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [WorkflowWaitLimits.MaxPollingRunsKey] = value }).Build();
    }

    // ---- what a poll can answer ---------------------------------------------------------------------

    [Fact]
    public async Task A_module_trigger_polls_through_PollAsync_beside_the_core_triggers()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        PollTrigger.Script(gate).Answers.Enqueue(WorkflowPollResult.Done(new Dictionary<string, string> { ["video"] = "v-42", ["result"] = "not mine" }, 200));
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate, capture: ["result", "video"]);
            await DrainAsync(runner, run.Id);
            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        var step = done.Actions[0];
        PollTrigger.Script(gate).Calls.Should().Be(1, "the module's PollAsync was reached through the wrapper the registry builds");
        done.Status.Should().Be(RunStatus.Succeeded, step.Error);
        step.Outputs.Should().Contain("video", "v-42").And.Contain("result", "ConditionMet", "a trigger cannot set result");
        step.Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
        step.Wait.Poll!.Count.Should().Be(1);
        step.Wait.Poll.NextAt.Should().BeNull();
        step.Attempts.Should().Be(2, "the park and the step that ended it");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);

        using var scope = services.CreateScope();
        var triggers = scope.ServiceProvider.GetServices<IWorkflowWaitTrigger>().ToList();
        triggers.Select(t => t.Kind).Should().Contain(["EntryState", "EntryField", "ActionLink", Kind]);

        var entry = new Content { Id = Guid.NewGuid(), ContentType = "article" };
        var context = new WorkflowContext { Parameters = [], Content = entry, TriggerEvent = WorkflowEvents.Published };
        var poll = triggers.Single(t => t.Kind == PollWaitTrigger.KindName);
        var refused = await poll.PollAsync(context, new WorkflowWait { Kind = poll.Kind }, Ct);
        refused.IsFailed.Should().BeTrue("core's Poll trigger polls, and a step that names no request cannot");
        refused.Reason.Should().Contain("Request is required");

        foreach (var core in triggers.Where(t => !t.Kind.Contains('.') && t != poll))
        {
            (await core.PollAsync(context, new WorkflowWait { Kind = core.Kind }, Ct)).IsWaiting.Should().BeTrue(
                $"{core.Kind} does not poll, and the default answer asks for nothing");
        }
    }

    [Fact]
    public async Task A_failed_poll_fails_the_step_with_the_reason_the_trigger_gave()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        PollTrigger.Script(gate).Answers.Enqueue(WorkflowPollResult.Failed("The job reported a failed state: 'cancelled'.", 200));
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var step = (await _harness.LoadRunAsync(run.Id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Failed);
        step.Retryable.Should().BeFalse();
        step.Error.Should().Be("The job reported a failed state: 'cancelled'.");
        step.ResponseStatus.Should().Be(200);
        PollTrigger.Script(gate).Calls.Should().Be(1, "a failed step is not polled again");
        step.Wait!.Poll!.Count.Should().Be(1, "the poll that failed the step is counted");
        step.Wait.Poll.LastOutcome.Should().Be(WorkflowPollOutcome.Failed);
        step.Wait.Poll.LastHttpStatus.Should().Be(200);
        step.Wait.Poll.NextAt.Should().BeNull("no poll is due once the step ended");
        barakoCMS.Features.WorkflowRuns.WaitResponse.From(step.Wait, parked: false).Poll!.NextPollAt.Should().BeNull();
    }

    [Fact]
    public async Task Three_bad_polls_in_a_row_fail_the_step_and_a_good_one_resets_the_count()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        var answers = PollTrigger.Script(gate).Answers;
        answers.Enqueue(WorkflowPollResult.Bad(WorkflowPollOutcome.BadStatus, 503));
        answers.Enqueue(WorkflowPollResult.Bad(WorkflowPollOutcome.NotJson, 200));
        answers.Enqueue(WorkflowPollResult.Waiting(200));
        answers.Enqueue(WorkflowPollResult.Bad(WorkflowPollOutcome.TimedOut));
        answers.Enqueue(WorkflowPollResult.Bad(WorkflowPollOutcome.BadStatus, 500));
        answers.Enqueue(WorkflowPollResult.Bad(WorkflowPollOutcome.BadStatus, 503));
        WorkflowRun run = null!;
        var failuresAfter = new List<int>();

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);

            for (var tick = 1; tick <= 6; tick++)
            {
                await MakeDueAsync(run.Id);
                await DrainAsync(runner, run.Id);
                var wait = (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!;
                failuresAfter.Add(wait.Poll?.Failures ?? -1);
            }
        });

        failuresAfter.Should().Equal([1, 2, 0, 1, 2, 3], "the good poll in the middle began the count again, and the third bad one in a row ended the step and is counted");
        var done = await _harness.LoadRunAsync(run.Id);
        var step = done.Actions[0];
        PollTrigger.Script(gate).Calls.Should().Be(6);
        step.Status.Should().Be(AttemptStatus.Failed);
        step.Retryable.Should().BeFalse();
        step.Error.Should().Be("The poll failed 3 times in a row. The last answer was HTTP 503.");
        step.Wait!.Poll!.Count.Should().Be(6, "every poll is counted, the ones that ended the step included");
        step.Wait.Poll.LastOutcome.Should().Be(WorkflowPollOutcome.BadStatus);
        step.Wait.Poll.NextAt.Should().BeNull();
        step.Attempts.Should().Be(2, "the park and the step that failed");
    }

    [Theory]
    [InlineData(WorkflowPollOutcome.BadStatus, 401)]
    [InlineData(WorkflowPollOutcome.BadStatus, 403)]
    [InlineData(WorkflowPollOutcome.Refused, null)]
    public async Task A_refused_poll_fails_the_step_at_once(WorkflowPollOutcome outcome, int? status)
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        PollTrigger.Script(gate).Answers.Enqueue(WorkflowPollResult.Bad(outcome, status));
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var step = (await _harness.LoadRunAsync(run.Id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Failed);
        step.Error.Should().Contain("refused");
        if (status is { } code)
        {
            step.Error.Should().Contain($"HTTP {code}");
        }

        PollTrigger.Script(gate).Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_poll_that_throws_is_a_bad_one_and_its_text_is_kept_nowhere()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        const string secret = "tok_live_this-must-not-be-kept";
        PollTrigger.Script(gate).Throws = new InvalidOperationException(secret);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var stored = await _harness.LoadRunAsync(run.Id);
        stored.Status.Should().Be(RunStatus.Parked, "one bad poll does not end the wait");
        stored.Actions[0].Wait!.Poll!.LastOutcome.Should().Be(WorkflowPollOutcome.Unknown);
        stored.Actions[0].Wait!.Poll!.Failures.Should().Be(1);
        JsonSerializer.Serialize(stored).Should().NotContain(secret);
    }

    [Fact]
    public async Task A_poll_that_runs_past_its_time_is_a_bad_poll_and_holds_the_runner_no_longer()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        PollTrigger.Script(gate).Hang = true;
        WorkflowRun run = null!;
        var held = new System.Diagnostics.Stopwatch();

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            await MakeDueAsync(run.Id);

            held.Start();
            await DrainAsync(runner, run.Id);
            held.Stop();
        });

        held.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(25), "the poll ignores its token and the runner stops waiting for it after ten seconds");
        var wait = (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!;
        wait.Poll!.LastOutcome.Should().Be(WorkflowPollOutcome.TimedOut);
        wait.Poll.Failures.Should().Be(1);
    }

    // ---- the deadline ---------------------------------------------------------------------------

    [Fact]
    public async Task The_deadline_and_a_tick_due_together_resume_the_run_once()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);

            await EditAsync(run.Id, r =>
            {
                var wait = r.Actions[0].Wait!;
                wait.Poll!.NextAt = DateTimeOffset.UtcNow.AddMinutes(-3);
                wait.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
            });
            await DrainAsync(runner, run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        var step = done.Actions[0];
        PollTrigger.Script(gate).Calls.Should().Be(1, "the claim has one reason, the deadline, and its last poll is the only one");
        step.Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
        step.Status.Should().Be(AttemptStatus.Failed);
        step.Error.Should().StartWith("The wait timed out.");
        step.Attempts.Should().Be(2);
        step.Wait.Poll!.Count.Should().Be(1, "the poll at the deadline is counted though it found nothing");
        step.Wait.Poll.LastOutcome.Should().Be(WorkflowPollOutcome.Waiting);
        step.Wait.Poll.NextAt.Should().BeNull();
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task The_deadline_polls_once_more_and_a_job_that_finished_late_is_not_a_timeout()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        PollTrigger.Script(gate).Answers.Enqueue(WorkflowPollResult.Done(new Dictionary<string, string> { ["video"] = "late" }));
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate, capture: ["result", "video"]);
            await DrainAsync(runner, run.Id);
            await EditAsync(run.Id, r => r.Actions[0].Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1));
            await DrainAsync(runner, run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        PollTrigger.Script(gate).Calls.Should().Be(1);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet").And.Contain("video", "late");
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
    }

    // ---- stopping and showing the run ----------------------------------------------------------------

    [Fact]
    public async Task Cancelling_a_run_while_its_poll_is_in_flight_ends_the_wait_and_schedules_no_tick()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        var admin = await _harness.AdminAsync();
        PollTrigger.Script(gate).Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            await MakeDueAsync(run.Id);

            var ticking = TickAsync(runner, gate);
            await PollTrigger.Script(gate).Entered.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            (await admin.PostAsync($"/api/workflow-runs/{run.Id}/cancel", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
            PollTrigger.Script(gate).Release!.SetResult();
            await ticking;

            var recorded = await _harness.LoadRunAsync(run.Id);
            recorded.Actions[0].Status.Should().Be(AttemptStatus.Cancelled, "the poll answered, and the wait it would park on is over");

            await DrainAsync(runner, run.Id);
        });

        var stopped = await _harness.LoadRunAsync(run.Id);
        stopped.Status.Should().Be(RunStatus.Cancelled);
        stopped.NextDueAt.Should().BeNull("no tick is scheduled");
        stopped.ParkedKey.Should().BeNull();
        PollTrigger.Script(gate).Calls.Should().Be(1);
        WorkflowStopHarness.TimesRun(stopped.Actions[1]).Should().Be(0);
    }

    [Fact]
    public async Task The_run_view_serves_deadline_last_poll_and_next_poll_and_no_response_value()
    {
        var services = Host();
        var admin = await _harness.AdminAsync();
        var runner = RunnerOn(services);
        var open = NewGate();
        var finished = NewGate();
        const string responseValue = "a-value-from-the-service-3f9";
        PollTrigger.Script(open).Answers.Enqueue(WorkflowPollResult.Waiting(200));
        PollTrigger.Script(finished).Answers.Enqueue(WorkflowPollResult.Done(new Dictionary<string, string> { ["secret"] = responseValue }, 200));
        WorkflowRun waiting = null!, ended = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            waiting = await SeedAsync(open);
            ended = await SeedAsync(finished);
            await DrainAsync(runner, waiting.Id, ended.Id);
            await MakeDueAsync(waiting.Id);
            await MakeDueAsync(ended.Id);
            await DrainAsync(runner, waiting.Id, ended.Id);
        });

        var res = await admin.GetAsync($"/api/workflow-runs/{waiting.Id}", Ct);
        var body = await res.Content.ReadAsStringAsync(Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(open, "the key a signal finds the wait by is not served");
        using var doc = JsonDocument.Parse(body);
        var wait = doc.RootElement.GetProperty("wait");
        wait.GetProperty("deadline").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UtcNow);
        IsNullOrMissing(wait, "resumedBy").Should().BeTrue("a wait that was polled is still open");
        var poll = wait.GetProperty("poll");
        poll.GetProperty("intervalSeconds").GetInt32().Should().Be(300);
        poll.GetProperty("polls").GetInt32().Should().Be(1);
        poll.GetProperty("maxPolls").GetInt64().Should().Be(24, "two hours at five minutes");
        poll.GetProperty("lastOutcome").GetString().Should().Be("Waiting");
        poll.GetProperty("lastHttpStatus").GetInt32().Should().Be(200);
        poll.GetProperty("lastPolledAt").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
        poll.GetProperty("nextPollAt").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(4));

        var endedRes = await admin.GetAsync($"/api/workflow-runs/{ended.Id}", Ct);
        var endedBody = await endedRes.Content.ReadAsStringAsync(Ct);
        endedBody.Should().NotContain(responseValue, "what the service answered is never stored, and the workflow did not capture it");
        using var endedDoc = JsonDocument.Parse(endedBody);
        var endedWait = endedDoc.RootElement.GetProperty("actions")[0].GetProperty("wait");
        endedWait.GetProperty("resumedBy").GetString().Should().Be("ConditionMet");
        endedWait.GetProperty("poll").GetProperty("polls").GetInt32().Should().Be(1);
        IsNullOrMissing(endedWait.GetProperty("poll"), "nextPollAt").Should().BeTrue();
    }

    [Fact]
    public void A_wait_resumed_by_a_poll_reads_as_open()
    {
        var wait = new WorkflowWait
        {
            Kind = Kind, Key = "k", Deadline = DateTimeOffset.UtcNow.AddHours(1),
            ResumedBy = WorkflowResume.Poll, ResumedAt = DateTimeOffset.UtcNow,
            Poll = new WorkflowWaitPoll { EverySeconds = 60, Count = 3 },
        };

        var served = barakoCMS.Features.WorkflowRuns.WaitResponse.From(wait);

        served.ResumedBy.Should().BeNull();
        served.ResumedAt.Should().BeNull();
        served.Poll!.Polls.Should().Be(3);

        var soon = DateTimeOffset.UtcNow.AddMinutes(5);
        var open = new WorkflowWait { Kind = Kind, Key = "k", Deadline = DateTimeOffset.UtcNow.AddHours(1), Poll = new WorkflowWaitPoll { EverySeconds = 300, NextAt = soon } };
        barakoCMS.Features.WorkflowRuns.WaitResponse.From(open).Poll!.NextPollAt.Should().Be(soon);
        barakoCMS.Features.WorkflowRuns.WaitResponse.From(open, parked: false).Poll!.NextPollAt.Should().BeNull("a poll is due only while the step is parked");
        barakoCMS.Features.WorkflowRuns.WaitResponse.From(new WorkflowWait { ResumedBy = WorkflowResume.TimedOut, ResumedAt = DateTimeOffset.UtcNow })
            .ResumedBy.Should().Be("TimedOut", "every other reason is served as it was");
    }

    [Fact]
    public void NextDueAt_is_the_earlier_of_the_next_poll_and_the_deadline()
    {
        var deadline = DateTimeOffset.UtcNow.AddHours(2);
        var soon = DateTimeOffset.UtcNow.AddMinutes(5);

        ParkedWith(new WorkflowWaitPoll { EverySeconds = 300, NextAt = soon }, deadline).NextDueAt.Should().Be(soon);
        ParkedWith(new WorkflowWaitPoll { EverySeconds = 300, NextAt = null }, deadline).NextDueAt.Should().Be(deadline, "no poll is due before the deadline");
        ParkedWith(new WorkflowWaitPoll { EverySeconds = 300, NextAt = deadline.AddMinutes(1) }, deadline).NextDueAt.Should().Be(deadline);
        ParkedWith(null, deadline).NextDueAt.Should().Be(deadline, "a wait that does not poll is due at its deadline, as before");
        ParkedWith(new WorkflowWaitPoll { EverySeconds = 300, NextAt = soon }, deadline).ParkedPolling.Should().BeTrue();
        ParkedWith(null, deadline).ParkedPolling.Should().BeFalse();

        static WorkflowRun ParkedWith(WorkflowWaitPoll? poll, DateTimeOffset deadline)
        {
            var run = new WorkflowRun
            {
                Actions = [new WorkflowActionAttempt
                {
                    Ordinal = 0, Status = AttemptStatus.Parked,
                    Wait = new WorkflowWait { Kind = "EntryState", Key = "k", Deadline = deadline, Poll = poll },
                }],
            };
            run.Recompute();
            return run;
        }
    }

    [Fact]
    public async Task A_poll_that_answers_nothing_is_a_bad_poll()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        PollTrigger.Script(gate).ReturnsNull = true;
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var stored = await _harness.LoadRunAsync(run.Id);
        stored.Status.Should().Be(RunStatus.Parked, "one bad poll does not end the wait");
        stored.Actions[0].Wait!.Poll!.LastOutcome.Should().Be(WorkflowPollOutcome.Unknown);
        stored.Actions[0].Wait!.Poll!.Failures.Should().Be(1);
    }

    [Fact]
    public async Task A_job_found_failed_at_the_deadline_fails_the_step_with_its_reason_and_is_not_a_timeout()
    {
        var services = Host();
        var gate = NewGate();
        var runner = RunnerOn(services);
        PollTrigger.Script(gate).Answers.Enqueue(WorkflowPollResult.Failed("The job reported a failed state: 'cancelled'."));
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            await EditAsync(run.Id, r => r.Actions[0].Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1));
            await DrainAsync(runner, run.Id);
        });

        var step = (await _harness.LoadRunAsync(run.Id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Failed);
        step.Error.Should().Be("The job reported a failed state: 'cancelled'.");
        step.Wait!.Poll!.Count.Should().Be(1);
        step.Wait.Poll.LastOutcome.Should().Be(WorkflowPollOutcome.Failed);
        PollTrigger.Script(gate).Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_module_poller_is_not_asked_in_a_scratch_tenant_and_its_wait_stays_parked_until_the_deadline()
    {
        var services = ScratchHost();
        var gate = NewGate();
        var runner = RunnerOn(services);
        WorkflowRun run = null!;
        WorkflowActionAttempt afterTick = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);
            await MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
            afterTick = (await _harness.LoadRunAsync(run.Id)).Actions[0];

            await EditAsync(run.Id, r => r.Actions[0].Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1));
            await DrainAsync(runner, run.Id);
        });

        afterTick.Status.Should().Be(AttemptStatus.Parked, "the tick ran and found nothing, since nothing was asked");
        afterTick.Wait!.Poll!.Count.Should().Be(1);
        var step = (await _harness.LoadRunAsync(run.Id)).Actions[0];
        step.Error.Should().StartWith("The wait timed out.");
        PollTrigger.Script(gate).Calls.Should().Be(0, "a configuration test must not reach a real service, at a tick or at the deadline");
    }

    [Fact]
    public async Task A_poll_that_parks_the_step_again_is_not_counted_as_an_attempt_in_the_metrics()
    {
        var services = Host();
        var gate = NewGate();
        var registry = Prometheus.Metrics.NewCustomRegistry();
        var runner = RunnerOn(services, metrics: new WorkflowMetrics(registry));
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(gate);
            await DrainAsync(runner, run.Id);

            for (var tick = 1; tick <= 3; tick++)
            {
                await MakeDueAsync(run.Id);
                await DrainAsync(runner, run.Id);
            }
        });

        PollTrigger.Script(gate).Calls.Should().Be(3);
        using var stream = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(stream, Ct);
        var parked = System.Text.Encoding.UTF8.GetString(stream.ToArray()).Split('\n')
            .Where(line => line.StartsWith("barakocms_workflow_attempts_total{", StringComparison.Ordinal) && line.Contains("outcome=\"parked\"", StringComparison.Ordinal))
            .Sum(line => double.Parse(line[(line.LastIndexOf(' ') + 1)..], CultureInfo.InvariantCulture));
        parked.Should().Be(1, "the park is the one attempt, and a tick that parks again is not another");
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static bool IsNullOrMissing(JsonElement element, string name) =>
        !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

    private static int _gates;

    private static string NewGate() => $"poll-{Interlocked.Increment(ref _gates)}-{Guid.NewGuid():N}"[..28];

    /// <summary>One host with the scripted poller added the way a module adds a wait trigger, shared by the tests of this class.</summary>
    private IServiceProvider Host()
    {
        lock (HostLock)
        {
            if (_host is not null && ReferenceEquals(_hostOf, fixture) && IsUp(_host))
            {
                return _host;
            }

            var derived = fixture.WithWebHostBuilder(b => b.ConfigureServices(services =>
            {
                new ModuleWorkflowWaitRegistry().For(services, new TestModule("Test")).Add<PollTrigger>(Kind);
                new ModuleWorkflowActionRegistry().For(services, new TestModule("Test")).Add<ParkerAction>(ParkerType);
            }));

            _hostOf = fixture;
            return _host = derived.Services;
        }
    }

    /// <summary>A host whose scopes capture what they would send, as a scratch tenant's do, with the scripted poller on it.</summary>
    private IServiceProvider ScratchHost() => (_scratch ??= fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
    {
        services.RemoveAll<barakoCMS.Core.Interfaces.IOutboundCapture>();
        services.AddScoped<barakoCMS.Core.Interfaces.IOutboundCapture>(_ => new ActiveCapture());
        new ModuleWorkflowWaitRegistry().For(services, new TestModule("Test")).Add<PollTrigger>(Kind);
    }))).Services;

    private static bool IsUp(IServiceProvider services)
    {
        try
        {
            services.GetService<IHostApplicationLifetime>();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static WorkflowRunner RunnerOn(IServiceProvider services, Dictionary<string, string>? settings = null, WorkflowMetrics? metrics = null) => new(
        services,
        services.GetRequiredService<ILogger<WorkflowRunner>>(),
        new ConfigurationBuilder()
            .AddConfiguration(services.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection((settings ?? []).ToDictionary(p => p.Key, p => (string?)p.Value))
            .Build(),
        metrics ?? services.GetRequiredService<WorkflowMetrics>());

    /// <summary>A run of a module step that parks the way <see cref="ParkerAction"/> is told to, and then the counting step.</summary>
    private async Task<WorkflowRun> SeedParkerAsync(string mode, string key)
    {
        var entry = await _harness.StoreContentAsync();
        var step = WorkflowStopHarness.Waiting(ParkerType, due: true);
        step.Parameters = new() { ["Mode"] = mode, ["Key"] = key };

        return await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [step, WorkflowStopHarness.Waiting(due: true)], shape: r => r.ContentType = "article");
    }

    /// <summary>A run of a Wait step on the scripted poller and then the counting step.</summary>
    private async Task<WorkflowRun> SeedAsync(string gate, string every = "5", string timeout = "2h", string[]? capture = null)
    {
        var entry = await _harness.StoreContentAsync();
        var step = WorkflowStopHarness.Waiting("Wait", due: true);
        step.Parameters = new() { ["Until"] = Kind, ["Gate"] = gate, ["EveryMinutes"] = every, ["Timeout"] = timeout };
        step.Capture = [.. capture ?? ["result"]];

        return await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [step, WorkflowStopHarness.Waiting(due: true)], shape: r => r.ContentType = "article");
    }

    /// <summary>Runs a runner until none of the runs is due, as the harness does.</summary>
    private async Task DrainAsync(WorkflowRunner runner, params Guid[] ids)
    {
        while (await runner.RunOnceAsync(Ct))
        {
            if (!await AnyDueAsync(ids))
            {
                return;
            }
        }
    }

    /// <summary>Runs passes until the poll of the gate has been made, which is the pass that does not return while the poll is held.</summary>
    private static Task TickAsync(WorkflowRunner runner, string gate) => Task.Run(async () =>
    {
        while (PollTrigger.Script(gate).Calls == 0 && await runner.RunOnceAsync(Ct))
        {
        }
    }, Ct);

    private async Task<bool> AnyDueAsync(Guid[] ids)
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>()
            .Where(WorkflowExecutors.DueFor(WorkflowExecutors.BuiltIn, DateTimeOffset.UtcNow))
            .Where(r => r.Id.IsOneOf(ids))
            .AnyAsync(Ct);
    }

    /// <summary>Takes ten minutes off the next poll of the parked step, which makes it due and leaves the deadline where it was.</summary>
    private Task MakeDueAsync(Guid runId) => EditAsync(runId, run =>
    {
        var poll = run.Actions[0].Wait!.Poll!;
        poll.NextAt = (poll.NextAt ?? DateTimeOffset.UtcNow) - TimeSpan.FromMinutes(10);
    });

    private async Task EditAsync(Guid runId, Action<WorkflowRun> change)
    {
        await using var session = _harness.Store.LightweightSession();
        var run = (await session.LoadAsync<WorkflowRun>(runId, Ct))!;

        change(run);
        run.Recompute();
        session.Update(run);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<int> ParkedCountAsync()
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked, Ct);
    }

    private async Task<int> ParkedPollingCountAsync()
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked && r.ParkedPolling, Ct);
    }

    private sealed class TestModule(string name) : IBarakoModule
    {
        public string Name { get; } = name;
        public string Version => "1.0.0";
        public void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }
    }

    /// <summary>What the polls of one gate answer, and how many were made.</summary>
    private sealed class PollScript
    {
        public int Calls;

        public readonly ConcurrentQueue<WorkflowPollResult> Answers = new();

        /// <summary>Set when a poll begins.</summary>
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, a poll waits for it before it answers.</summary>
        public TaskCompletionSource? Release { get; set; }

        public Exception? Throws { get; set; }

        /// <summary>A poll that never ends and ignores its token.</summary>
        public bool Hang { get; set; }

        /// <summary>Run on the wait the trigger is handed.</summary>
        public Action<WorkflowWait>? Mutate { get; set; }

        /// <summary>A poll that answers nothing at all.</summary>
        public bool ReturnsNull { get; set; }

        /// <summary>How many times the step asked whether the wait was met.</summary>
        public int IsMetCalls;
    }

    /// <summary>A wait trigger written the way a module would: it polls a job named by its gate.</summary>
    private sealed class PollTrigger : IWorkflowWaitTrigger
    {
        private static readonly ConcurrentDictionary<string, PollScript> Scripts = new();

        public static PollScript Script(string gate) => Scripts.GetOrAdd(gate, _ => new PollScript());

        public string Kind => "ignored, the registry names it";

        public Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct)
        {
            if (!context.Parameters.TryGetValue("Gate", out var gate))
            {
                return Task.FromResult(WorkflowWaitTarget.Refused("Gate is required."));
            }

            var every = double.Parse(context.Parameters.GetValueOrDefault("EveryMinutes") ?? "5", CultureInfo.InvariantCulture);
            return Task.FromResult(WorkflowWaitTarget.Of(gate, "the scripted job to finish") with { PollEvery = TimeSpan.FromMinutes(every) });
        }

        public Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct)
        {
            Interlocked.Increment(ref Script(wait.Key).IsMetCalls);
            return Task.FromResult(false);
        }

        public async Task<WorkflowPollResult> PollAsync(WorkflowContext context, WorkflowWait wait, CancellationToken ct)
        {
            var script = Script(wait.Key);
            Interlocked.Increment(ref script.Calls);
            script.Mutate?.Invoke(wait);
            script.Entered.TrySetResult();

            if (script.ReturnsNull)
            {
                return null!;
            }

            if (script.Hang)
            {
                await Task.Delay(Timeout.Infinite, CancellationToken.None);
            }

            if (script.Release is { } release)
            {
                await release.Task.WaitAsync(ct);
            }

            if (script.Throws is { } boom)
            {
                throw boom;
            }

            return script.Answers.TryDequeue(out var answer) ? answer : WorkflowPollResult.Waiting();
        }
    }

    /// <summary>
    /// A module step that parks with a poll, and asks for what a poll that parks again may not do. It is the only way to
    /// reach the runner's own checks, since the Wait step cannot ask for these.
    /// </summary>
    private sealed class ParkerAction : IWorkflowAction
    {
        public string Type => ParkerType;

        public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
            Task.FromResult(WorkflowActionResult.PermanentFailure("Runs only as a step of a run."));

        public Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct)
        {
            var mode = context.Parameters["Mode"];
            var ticking = context.Resumed == WorkflowResume.Poll;
            var wait = new WorkflowWait
            {
                Kind = ParkerType,
                Key = context.Parameters["Key"],
                Description = "a parked module step",
                Deadline = context.Wait?.Deadline ?? DateTimeOffset.UtcNow.AddHours(2),
                Poll = new WorkflowWaitPoll { EverySeconds = context.Wait?.Poll?.EverySeconds ?? 60 },
            };

            switch (mode)
            {
                case "TooOften":
                    wait.Poll!.EverySeconds = 30;
                    break;
                case "TooMany":
                    wait.Deadline = DateTimeOffset.UtcNow.AddHours(9);
                    break;
                case "MovesDeadline" when ticking:
                    wait.Deadline = wait.Deadline.AddDays(1);
                    break;
                case "ChangesInterval" when ticking:
                    wait.Poll!.EverySeconds = 120;
                    break;
                case "ChangesKey" when ticking:
                    wait.Key += "-other";
                    break;
                case "EndsPolling" when ticking:
                    wait.Poll = null;
                    break;
            }

            return Task.FromResult(WorkflowActionResult.Park(wait));
        }
    }

    /// <summary>The capture a scratch tenant's scope holds: active, and it keeps nothing.</summary>
    private sealed class ActiveCapture : barakoCMS.Core.Interfaces.IOutboundCapture
    {
        public bool Active => true;

        public string Tenant => "scratch";

        public bool Record(string kind, IReadOnlyDictionary<string, string?> fields) => false;

        public IReadOnlyList<barakoCMS.Core.Interfaces.CapturedOutbound> Items => [];

        public bool Truncated => false;

        public void SetResponse(string key, barakoCMS.Core.Interfaces.CannedResponse response)
        {
        }

        public barakoCMS.Core.Interfaces.CannedResponse ResponseFor(string key) => barakoCMS.Core.Interfaces.CannedResponse.Default;
    }
}
