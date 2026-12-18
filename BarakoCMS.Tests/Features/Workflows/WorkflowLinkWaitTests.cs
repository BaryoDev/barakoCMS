using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Events;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Erasure;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Connectors;
using FluentAssertions;
using JasperFx.Events;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1203, slice 3, second pass: a Wait step with <c>Until</c> set to <c>ActionLink</c> parks its run
/// until a link for a named transition of an entry is confirmed after the run began, and the run resumes once.
/// </summary>
/// <remarks>
/// <para>
/// Every run is seeded and driven by a runner of the test's own, with the hosted runners stopped, and every
/// run a test seeds is removed when it ends. A link is made and confirmed through the public route of a host
/// that has action links on. The events a confirmation raised are handed to <c>WorkflowProjection</c> by the
/// test, so what a signal did is read from the stored run and not waited for. The hosted daemon is not paused
/// and may project the same events: a test that confirms for real asserts only what is the same whoever
/// projects first, and a test that counts what its own signal resumed makes no event the daemon could project
/// (its entry is stored with no transition, and its marks are stored by hand).
/// </para>
/// <para>
/// A mark seeded by hand is how a link confirmed at a chosen moment, in another tenant, or before the
/// column was kept, is made without the route.
/// </para>
/// </remarks>
[Collection("Integration2")]
public class WorkflowLinkWaitTests : IAsyncDisposable
{
    private const string Approve = "Approve";

    private static readonly object HostGate = new();
    private static WebApplicationFactory<Program>? _on;
    private static int _ip;
    private static readonly LinkLogs Logs = new();

    private readonly IntegrationTestFixture fixture;
    private readonly WorkflowStopHarness _harness;
    private readonly WebApplicationFactory<Program> _links;
    private readonly List<(string? Tenant, Guid Entry)> _marked = [];

    // The host with links on is built here, before a test stops the hosted runners, so its own runner is one of those stopped.
    public WorkflowLinkWaitTests(IntegrationTestFixture fixture)
    {
        this.fixture = fixture;
        _harness = new WorkflowStopHarness(fixture);
        _links = LinksOn(fixture);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A run left Pending or Running is claimed by whichever runner looks next, so each test takes its runs and marks away.
    public async ValueTask DisposeAsync()
    {
        await _harness.RemoveSeededAsync();

        foreach (var tenant in _marked.Select(m => m.Tenant).Distinct())
        {
            await using var session = tenant is null ? _harness.Store.LightweightSession() : _harness.Store.LightweightSession(tenant);
            foreach (var entry in _marked.Where(m => m.Tenant == tenant).Select(m => m.Entry))
            {
                session.DeleteWhere<ActionLinkUse>(u => u.ContentId == entry);
            }

            await session.SaveChangesAsync(CancellationToken.None);
        }
    }

    private static WebApplicationFactory<Program> LinksOn(IntegrationTestFixture fixture)
    {
        lock (HostGate)
        {
            return _on ??= fixture.WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(s =>
                {
                    s.AddSingleton<IStartupFilter, TestRemoteIpFilter>();

                    // Serilog owns logging in the host and reads its sinks from the container, so a plain
                    // ILoggerProvider never sees a line.
                    s.AddSingleton<ILogEventSink>(Logs);
                });
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Workflows:ActionLinks:Enabled"] = "true",
                        ["App:BaseUrl"] = "https://cms.example.com",
                    }));
            });
        }
    }

    // ---- the wait resumes when a link is confirmed, and only then ---------------------------------

    [Fact]
    public async Task A_run_waiting_for_a_link_resumes_when_the_link_is_confirmed()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));

            var parked = await _harness.LoadRunAsync(run.Id);
            parked.ParkedKey.Should().Be(ActionLinkWaitTrigger.KeyOf(s.EntryId));
            parked.NextDueAt.Should().Be(parked.Actions[0].Wait!.Deadline);
            var wait = parked.Actions[0].Wait!;
            wait.Kind.Should().Be("ActionLink");
            wait.Expect.Should().Be(Approve);
            wait.Description.Should().Be($"a link for the '{Approve}' transition on an entry of type '{s.Type}' to be answered");
            DateTimeOffset.Parse(wait.Baseline!, CultureInfo.InvariantCulture).Should().Be(parked.CreatedAt, "the baseline is the run's stored start");

            var before = await VersionAsync(s.EntryId);
            var confirmed = await ConfirmAsync(s, Approve);
            confirmed.StatusCode.Should().Be(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync(Ct));
            (await ProjectSinceAsync(s.EntryId, before)).Should().BePositive("the confirmation raised the transition event");

            (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet);
            await DrainAsync(run.Id);
        });

        var mark = await MarksOfAsync(s.EntryId);
        mark.Should().NotBeEmpty();
        mark.Should().OnlyContain(u => u.Transition == Approve, "the confirmation names the transition it made");

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task Previewing_a_link_stores_nothing_and_leaves_the_wait_parked()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));
            var before = await VersionAsync(s.EntryId);

            var preview = await Client().GetAsync($"/api/public/action-links/{Token(s, Approve)}", Ct);

            preview.StatusCode.Should().Be(HttpStatusCode.OK);
            (await VersionAsync(s.EntryId)).Should().Be(before, "a preview makes no transition");
            (await SignalAsync(s.EntryId)).Should().Be(0);
        });

        (await MarksOfAsync(s.EntryId)).Should().BeEmpty("a preview spends nothing");
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);
    }

    /// <summary>
    /// A transition no link made signals the wait too, and the wait reads the marks: none matches, so the run
    /// stays parked with its tries and its deadline as they were. A later confirmed link ends it.
    /// </summary>
    [Fact]
    public async Task A_transition_made_without_a_link_signals_and_leaves_the_wait_parked()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));
            var parked = await _harness.LoadRunAsync(run.Id);

            var before = await VersionAsync(s.EntryId);
            await TransitionAsync(s.EntryId, Approve);
            (await ProjectSinceAsync(s.EntryId, before)).Should().BePositive("the transition raised its event");

            var after = await _harness.LoadRunAsync(run.Id);
            after.Actions[0].Status.Should().Be(AttemptStatus.Parked);
            after.Actions[0].Wait!.ResumedBy.Should().BeNull();
            after.Actions[0].Attempts.Should().Be(parked.Actions[0].Attempts, "a signal that is not met costs the step no try");
            after.NextDueAt.Should().Be(parked.NextDueAt, "the run is not handed to the runner early");

            await TransitionAsync(s.EntryId, "Reopen");
            before = await VersionAsync(s.EntryId);
            (await ConfirmAsync(s, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
            await ProjectSinceAsync(s.EntryId, before);

            (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    [Fact]
    public async Task A_link_for_another_entry_or_another_transition_does_not_resume_it()
    {
        var s = await SubmittedEntryAsync();
        var other = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));

            (await ConfirmAsync(other, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await SignalAsync(s.EntryId)).Should().Be(0, "the link was for another entry");
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            var before = await VersionAsync(s.EntryId);
            var rejected = await ConfirmAsync(s, "Reject", new { data = new { RejectionReason = "no receipt" } });
            rejected.StatusCode.Should().Be(HttpStatusCode.OK, await rejected.Content.ReadAsStringAsync(Ct));
            (await ProjectSinceAsync(s.EntryId, before)).Should().BePositive();
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "the link was for another transition");
        });
    }

    /// <summary>
    /// A link confirmed after the run was made but before its wait began counts, and one confirmed before the
    /// run was made does not. The instant is the run's stored start, not the clock of the node running the step.
    /// </summary>
    [Fact]
    public async Task A_link_confirmed_after_the_run_started_but_before_the_wait_began_still_counts_and_one_before_does_not()
    {
        var early = await SubmittedEntryAsync();
        var late = await SubmittedEntryAsync();
        WorkflowRun counted = null!, notCounted = null!;

        // Confirmed before the late run is made, and after the early run was.
        var began = DateTimeOffset.UtcNow.AddHours(-1);
        (await ConfirmAsync(early, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ConfirmAsync(late, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            counted = await SeedAsync(early, LinkWait(Approve), r => r.CreatedAt = began);
            notCounted = await SeedAsync(late, LinkWait(Approve));
            await DrainAsync(counted.Id, notCounted.Id);
        });

        var met = await _harness.LoadRunAsync(counted.Id);
        met.Status.Should().Be(RunStatus.Succeeded, met.Actions[0].Error);
        met.Actions[0].Wait!.ParkedAt.Should().BeNull("it had already happened when the step began, so it never parked");
        met.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
        met.Actions[0].Wait!.Key.Should().Be(ActionLinkWaitTrigger.KeyOf(early.EntryId), "a later link wait of the run is matched on it");
        met.Actions[0].Wait!.AnsweredAt.Should().NotBeNull("the answer it took is kept for a later link wait of the run");
        met.Actions[0].Outputs.Should().Contain("result", "ConditionMet");

        var parked = await _harness.LoadRunAsync(notCounted.Id);
        parked.Status.Should().Be(RunStatus.Parked, "the link was confirmed before this run was made");
    }

    /// <summary>
    /// A link that lapsed, and one the entry moved on from, store no mark, so nothing tells the wait. It ends
    /// at its deadline and takes OnTimeout.
    /// </summary>
    [Fact]
    public async Task An_expired_link_and_an_entry_that_left_the_state_leave_the_wait_to_its_deadline_and_OnTimeout_runs()
    {
        var s = await SubmittedEntryAsync();
        var address = $"link-{Guid.NewGuid():N}@example.com";
        var wait = LinkWait(Approve);
        wait["OnTimeout"] = JsonSerializer.Serialize(new[]
        {
            new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
        });
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, wait);

            var expired = Token(s, Approve, DateTimeOffset.UtcNow.AddDays(-10));
            var stale = Token(s, Approve);
            (await Client().PostAsJsonAsync($"/api/public/action-links/{expired}", new { }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            var before = await VersionAsync(s.EntryId);
            await TransitionAsync(s.EntryId, "Reject", new() { ["RejectionReason"] = "no" });
            (await ProjectSinceAsync(s.EntryId, before)).Should().BePositive();
            (await Client().PostAsJsonAsync($"/api/public/action-links/{stale}", new { }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            (await MarksOfAsync(s.EntryId)).Should().BeEmpty("neither link was confirmed");
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            await ExpireAsync(run.Id);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "TimedOut");
        _links.Services.GetRequiredService<RecordingEmailService>().Messages.Should().Contain(m => m.To == address, "the OnTimeout branch ran");
    }

    [Fact]
    public async Task A_deadline_finds_the_confirmed_link_when_no_signal_arrived()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));

            // A mark stored by hand raises no event, so the daemon has nothing to project and nothing signals.
            await StoreMarkAsync(null, s.EntryId, Approve, DateTimeOffset.UtcNow);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "nothing signalled");

            await ExpireAsync(run.Id);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet");
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut, "the deadline woke it, and the step still found the link");
    }

    [Fact]
    public async Task Two_confirms_two_signals_and_the_deadline_resume_the_run_once()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));
            var first = Token(s, Approve);
            var second = Token(s, Approve);

            var before = await VersionAsync(s.EntryId);
            (await Client().PostAsJsonAsync($"/api/public/action-links/{first}", new { }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await Client().PostAsJsonAsync($"/api/public/action-links/{second}", new { }, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the entry left the state");
            await ProjectSinceAsync(s.EntryId, before);

            (await SignalAsync(s.EntryId)).Should().Be(0, "the first signal already resumed the run");
            (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet);

            await DrainAsync(run.Id);
        });

        (await MarksOfAsync(s.EntryId)).Should().HaveCount(1);
        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task The_condition_and_the_deadline_and_a_second_signal_run_the_step_after_the_wait_once()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));

            var before = await VersionAsync(s.EntryId);
            (await ConfirmAsync(s, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
            await ProjectSinceAsync(s.EntryId, before);
            (await SignalAsync(s.EntryId)).Should().Be(0);

            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    /// <summary>
    /// Two runs on one entry and transition that began at different times are judged each: a link confirmed
    /// between the two starts ends the earlier one and not the later.
    /// </summary>
    [Fact]
    public async Task Two_runs_parked_at_different_times_on_one_entry_and_transition_are_judged_each()
    {
        var type = "lnk-" + Guid.NewGuid().ToString("n")[..10];
        var entry = Guid.NewGuid();
        var earlier = DateTimeOffset.UtcNow.AddHours(-3);
        var later = DateTimeOffset.UtcNow.AddHours(-1);
        WorkflowRun first = null!, second = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await SeedTenantEntryAsync(null, type, entry);
            first = await SeedParkedAsync(null, entry, type, earlier);
            second = await SeedParkedAsync(null, entry, type, later);
            await StoreMarkAsync(null, entry, Approve, DateTimeOffset.UtcNow.AddHours(-2));

            woken = await SignalAsync(entry);
        });

        woken.Should().Be(1);
        (await ResumedByAsync(first.Id)).Should().Be(WorkflowResume.ConditionMet);
        (await _harness.LoadRunAsync(second.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "its run began after the link was confirmed");
    }

    [Fact]
    public async Task A_mark_left_for_an_entry_that_is_gone_answers_nothing()
    {
        var type = "lnk-" + Guid.NewGuid().ToString("n")[..10];
        var entry = Guid.NewGuid();
        WorkflowRun run = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedParkedAsync(null, entry, type, DateTimeOffset.UtcNow.AddHours(-1));
            await StoreMarkAsync(null, entry, Approve, DateTimeOffset.UtcNow);

            woken = await SignalAsync(entry);
        });

        woken.Should().Be(0, "no entry has this id");
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);
    }

    /// <summary>
    /// A run that waits for Approve and waits for Approve again, as a loop that reopens the entry between them does:
    /// the second wait starts from the end of the first and asks for an answer newer than the one the first took, so
    /// the first answer does not end it, and an answer after it does. The wait reads marks, not the entry's state, so
    /// the entry is not moved here, and nothing but the test's own signal resumes the run.
    /// </summary>
    [Fact]
    public async Task A_second_link_wait_in_one_run_asks_again_after_the_entry_went_back()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;
        var answered = WholeSecond(DateTimeOffset.UtcNow);

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedStepsAsync(
                s, [WaitStep(LinkWait(Approve)), WaitStep(LinkWait(Approve), due: false)], r => r.CreatedAt = answered.AddMinutes(-1));
            await DrainAsync(run.Id);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            await StoreMarkAsync(null, s.EntryId, Approve, answered);
            (await SignalAsync(s.EntryId)).Should().Be(1);
            await DrainAsync(run.Id);

            var between = await _harness.LoadRunAsync(run.Id);
            between.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, between.Actions[0].Error);
            between.Actions[0].Wait!.AnsweredAt.Should().Be(answered, "the step keeps the time of the answer it took");
            between.Actions[0].Wait!.Baseline.Should().BeNull();
            between.Actions[1].Status.Should().Be(AttemptStatus.Pending);

            await _harness.MakeDueAsync(run.Id);
            await DrainAsync(run.Id);

            var second = await _harness.LoadRunAsync(run.Id);
            second.Actions[1].Status.Should().Be(AttemptStatus.Parked, "the first answer is the one the first wait took");
            second.Actions[1].Wait!.Baseline.Should().EndWith("|" + answered.ToString("O", CultureInfo.InvariantCulture));

            await StoreMarkAsync(null, s.EntryId, Approve, DateTimeOffset.UtcNow);
            (await SignalAsync(s.EntryId)).Should().Be(1);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[1].Error);
    }

    /// <summary>
    /// The loop end to end, with real confirmations through the public route: the run waits for Approve, a link is
    /// confirmed, the entry is reopened, the run waits for Approve again, and only a second link ends the second wait.
    /// Each confirmation's transition is projected by the test, which owns the order; the daemon may project it too,
    /// which only signals again, so only the state each step is in is asserted.
    /// </summary>
    [Fact]
    public async Task A_loop_of_two_link_waits_takes_two_real_confirmations()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedStepsAsync(s, [WaitStep(LinkWait(Approve)), WaitStep(LinkWait(Approve), due: false)]);
            await DrainAsync(run.Id);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            var before = await VersionAsync(s.EntryId);
            var first = await ConfirmAsync(s, Approve);
            first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync(Ct));
            (await ProjectSinceAsync(s.EntryId, before)).Should().BePositive("the confirmation raised the transition event");
            await DrainAsync(run.Id);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Succeeded);

            before = await VersionAsync(s.EntryId);
            await TransitionAsync(s.EntryId, "Reopen");
            (await ProjectSinceAsync(s.EntryId, before)).Should().BePositive();
            await _harness.MakeDueAsync(run.Id);
            await DrainAsync(run.Id);
            (await _harness.LoadRunAsync(run.Id)).Actions[1].Status.Should().Be(
                AttemptStatus.Parked, "the first confirmation is the first wait's answer");

            before = await VersionAsync(s.EntryId);
            var second = await ConfirmAsync(s, Approve);
            second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync(Ct));
            (await ProjectSinceAsync(s.EntryId, before)).Should().BePositive();
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[1].Error);
        done.Actions.Take(2).Should().OnlyContain(a => a.Wait!.ResumedBy == WorkflowResume.ConditionMet);
        done.Actions[1].Wait!.AnsweredAt.Should().BeAfter(done.Actions[0].Wait!.AnsweredAt!.Value, "each wait took its own confirmation");
        (await MarksOfAsync(s.EntryId)).Should().HaveCount(2);
    }

    /// <summary>
    /// The second wait is matched with the first on the entry it resolved to, not on how the step wrote it: no
    /// Target, "subject", the entry's id in either form or case, a placeholder for it, or a ContentType given or left
    /// out. Each pair is one entry, so the answer the first wait took does not end the second.
    /// </summary>
    [Theory]
    [InlineData("none", "id")]
    [InlineData("subject", "upper-n")]
    [InlineData("placeholder", "none")]
    [InlineData("none", "type-only")]
    [InlineData("id", "placeholder")]
    public async Task A_second_link_wait_for_the_same_entry_written_another_way_is_not_met_by_the_first_answer(string first, string second)
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedStepsAsync(s, [WaitStep(Spelled(s, first)), WaitStep(Spelled(s, second), due: false)]);
            await DrainAsync(run.Id);
            var parked = await _harness.LoadRunAsync(run.Id);
            parked.Actions[0].Status.Should().Be(AttemptStatus.Parked, parked.Actions[0].Error);

            await StoreMarkAsync(null, s.EntryId, Approve, DateTimeOffset.UtcNow);
            (await SignalAsync(s.EntryId)).Should().Be(1);
            await DrainAsync(run.Id);
            await _harness.MakeDueAsync(run.Id);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[1].Status.Should().Be(AttemptStatus.Parked, $"'{first}' and '{second}' name one entry. {done.Actions[1].Error}");
        done.Actions[1].Wait!.Key.Should().Be(ActionLinkWaitTrigger.KeyOf(s.EntryId));
    }

    /// <summary>
    /// A Target written the same way in both steps that resolves to another entry the second time (a placeholder over
    /// a field that changed between them) is another entry: the first wait does not raise the second one's bound, so
    /// an answer for the second entry given before the first wait ended still ends it.
    /// </summary>
    [Fact]
    public async Task An_earlier_link_wait_on_another_entry_does_not_move_the_bound_even_when_written_the_same_way()
    {
        var s = await SubmittedEntryAsync();
        var one = await SameTypeEntryAsync(s);
        var two = await SameTypeEntryAsync(s);
        var wait = LinkWait(Approve);
        wait["Target"] = "{{data.Title}}";
        wait["ContentType"] = s.Type;
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await SetTitleAsync(s.EntryId, one.ToString());
            run = await SeedStepsAsync(s, [WaitStep(wait), WaitStep(wait, due: false)]);
            await DrainAsync(run.Id);
            var parked = await _harness.LoadRunAsync(run.Id);
            parked.Actions[0].Status.Should().Be(AttemptStatus.Parked, parked.Actions[0].Error);
            parked.ParkedKey.Should().Be(ActionLinkWaitTrigger.KeyOf(one));

            // The answer for the second entry lands while the first wait still waits.
            await StoreMarkAsync(null, two, Approve, DateTimeOffset.UtcNow);
            await StoreMarkAsync(null, one, Approve, DateTimeOffset.UtcNow);
            (await SignalAsync(one)).Should().Be(1);
            await DrainAsync(run.Id);

            await SetTitleAsync(s.EntryId, two.ToString());
            await _harness.MakeDueAsync(run.Id);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[1].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[1].Error);
        done.Actions[1].Wait!.Key.Should().Be(ActionLinkWaitTrigger.KeyOf(two));
        done.Actions[1].Wait!.ParkedAt.Should().BeNull("its own answer was there when it began");
    }

    /// <summary>
    /// The node that ended the first wait had a clock behind the node that confirmed the link, so the first wait's
    /// stored end is before the answer it took. The second wait still asks for a link confirmed strictly after that
    /// answer: a mark at that very instant is the answer itself and does not count, and one a millisecond later does.
    /// The floor is strict, the bound is not.
    /// </summary>
    [Fact]
    public async Task A_link_confirmed_at_the_instant_an_earlier_wait_took_its_answer_does_not_end_the_next_wait_whatever_the_end_says()
    {
        var s = await SubmittedEntryAsync();
        var answered = WholeSecond(DateTimeOffset.UtcNow.AddMinutes(-30));
        WorkflowRun run = null!;
        int later = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var first = WaitStep(LinkWait(Approve));
            first.Status = AttemptStatus.Succeeded;
            first.Attempts = 1;
            first.CompletedAt = answered.AddMinutes(-5);
            first.Wait = new WorkflowWait
            {
                Kind = ActionLinkWaitTrigger.KindName,
                Key = ActionLinkWaitTrigger.KeyOf(s.EntryId),
                Expect = Approve,
                Description = "a link to be answered",
                Deadline = answered.AddHours(1),
                ParkedAt = answered.AddMinutes(-20),
                ResumedBy = WorkflowResume.ConditionMet,
                ResumedAt = answered.AddMinutes(-5),
                AnsweredAt = answered,
            };

            await StoreMarkAsync(null, s.EntryId, Approve, answered);
            run = await SeedStepsAsync(s, [first, WaitStep(LinkWait(Approve))], r => r.CreatedAt = answered.AddHours(-1));
            await DrainAsync(run.Id);

            var parked = await _harness.LoadRunAsync(run.Id);
            parked.Actions[1].Status.Should().Be(AttemptStatus.Parked, "the only mark is the answer the first wait took. " + parked.Actions[1].Error);

            await StoreMarkAsync(null, s.EntryId, Approve, answered.AddMilliseconds(1));
            later = await SignalAsync(s.EntryId);
        });

        later.Should().Be(1, "a link confirmed after the first answer ends the second wait");
        (await _harness.LoadRunAsync(run.Id)).Actions[1].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
    }

    /// <summary>
    /// An earlier link wait for the same transition that kept no key, as an imported run's wait has, cannot be matched
    /// on its entry, so it is taken to be for the same one: its end still raises the bound, and the check fails closed.
    /// </summary>
    [Fact]
    public async Task An_earlier_link_wait_that_kept_no_key_still_raises_the_bound()
    {
        var s = await SubmittedEntryAsync();
        var began = DateTimeOffset.UtcNow.AddHours(-1);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var first = WaitStep(LinkWait(Approve));
            first.Status = AttemptStatus.Succeeded;
            first.Attempts = 1;
            first.CompletedAt = began.AddMinutes(30);
            first.Wait = new WorkflowWait
            {
                Kind = ActionLinkWaitTrigger.KindName,
                Key = string.Empty,
                Expect = Approve,
                Description = "a link to be answered",
                Deadline = began.AddHours(2),
                ResumedBy = WorkflowResume.ConditionMet,
                ResumedAt = began.AddMinutes(30),
            };

            await StoreMarkAsync(null, s.EntryId, Approve, began.AddMinutes(20));
            run = await SeedStepsAsync(s, [first, WaitStep(LinkWait(Approve))], r => r.CreatedAt = began);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[1].Status.Should().Be(
            AttemptStatus.Parked, "the mark is older than the end of an earlier wait that may have been for this entry. " + done.Actions[1].Error);
    }

    /// <summary>
    /// The same through the runner: the first wait is ended by the runner, which keeps the answer it took, and its
    /// stored end, of the wait and of the step, is then set back before that answer, as a node whose clock was behind
    /// would have written it.
    /// The second wait still does not take the first answer.
    /// </summary>
    [Fact]
    public async Task A_second_link_wait_is_not_met_by_the_first_answer_when_the_first_wait_ended_on_a_clock_behind()
    {
        var s = await SubmittedEntryAsync();
        var answered = WholeSecond(DateTimeOffset.UtcNow);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedStepsAsync(
                s, [WaitStep(LinkWait(Approve)), WaitStep(LinkWait(Approve), due: false)], r => r.CreatedAt = answered.AddMinutes(-1));
            await DrainAsync(run.Id);
            await StoreMarkAsync(null, s.EntryId, Approve, answered);
            (await SignalAsync(s.EntryId)).Should().Be(1);
            await DrainAsync(run.Id);

            await using (var session = _harness.Store.LightweightSession())
            {
                var stored = (await session.LoadAsync<WorkflowRun>(run.Id, Ct))!;
                stored.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, stored.Actions[0].Error);
                stored.Actions[0].CompletedAt = answered.AddMinutes(-10);
                stored.Actions[0].Wait!.ResumedAt = answered.AddMinutes(-10);
                session.Update(stored);
                await session.SaveChangesAsync(Ct);
            }

            await _harness.MakeDueAsync(run.Id);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[1].Status.Should().Be(AttemptStatus.Parked, "the first answer is older than what the second wait asks for. " + done.Actions[1].Error);
    }

    /// <summary>
    /// The first wait times out and its OnTimeout branch sends the reminder with a new link, which is confirmed while
    /// the branch still runs, so before the step ends. The next wait counts from the instant the first wait timed out,
    /// not from the end of its step, so that confirmation ends it. The branch's own step stores the mark, so the order
    /// is the test's and not a clock's.
    /// </summary>
    [Fact]
    public async Task A_link_confirmed_while_the_timeout_branch_of_an_earlier_wait_runs_ends_the_next_wait()
    {
        var s = await SubmittedEntryAsync();
        var hook = Guid.NewGuid().ToString("N");
        var first = LinkWait(Approve);
        first["OnTimeout"] = JsonSerializer.Serialize(new[]
        {
            new { Type = DrainProbeAction.ActionType, Parameters = new Dictionary<string, string> { ["RunId"] = hook, ["Mode"] = "ok" } },
        });
        DateTimeOffset? confirmed = null;
        DrainProbeAction.Hooks[hook] = async _ =>
        {
            confirmed = DateTimeOffset.UtcNow;
            await StoreMarkAsync(null, s.EntryId, Approve, confirmed.Value);
        };
        WorkflowRun run = null!;

        try
        {
            await _harness.WithHostedRunnerPausedAsync(async () =>
            {
                run = await SeedStepsAsync(s, [WaitStep(first), WaitStep(LinkWait(Approve), due: false)]);
                await DrainAsync(run.Id);
                (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

                await ExpireAsync(run.Id);
                await DrainAsync(run.Id);

                var between = await _harness.LoadRunAsync(run.Id);
                between.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, between.Actions[0].Error);
                between.Actions[0].Outputs.Should().Contain("result", "TimedOut");
                confirmed.Should().NotBeNull("the OnTimeout branch ran");
                between.Actions[0].CompletedAt.Should().BeAfter(confirmed!.Value, "the link was confirmed before the step ended");
                between.Actions[0].Wait!.ResumedAt.Should().BeBefore(confirmed.Value, "the wait had timed out when the link was confirmed");

                await _harness.MakeDueAsync(run.Id);
                await DrainAsync(run.Id);
            });
        }
        finally
        {
            DrainProbeAction.Hooks.TryRemove(hook, out _);
        }

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[1].Error);
        done.Actions[1].Wait!.ParkedAt.Should().BeNull("the link confirmed while the branch ran was there when the next wait began");
        done.Actions[1].Wait!.AnsweredAt.Should().NotBeNull();
    }

    /// <summary>
    /// A link confirmed before an earlier wait timed out still does not count twice. The first wait takes the answer,
    /// the second times out and runs its OnTimeout branch, and the third, counting from the instant the second timed
    /// out, does not take the first answer, and does take a link confirmed after it.
    /// </summary>
    [Fact]
    public async Task An_answer_from_before_an_earlier_wait_timed_out_does_not_end_the_wait_after_it()
    {
        var s = await SubmittedEntryAsync();
        var answered = WholeSecond(DateTimeOffset.UtcNow);
        var timesOut = LinkWait(Approve);
        timesOut["OnTimeout"] = JsonSerializer.Serialize(new[]
        {
            new { Type = DrainProbeAction.ActionType, Parameters = new Dictionary<string, string> { ["Mode"] = "ok" } },
        });
        WorkflowRun run = null!;
        int later = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedStepsAsync(
                s,
                [WaitStep(LinkWait(Approve)), WaitStep(timesOut, due: false), WaitStep(LinkWait(Approve), due: false)],
                r => r.CreatedAt = answered.AddMinutes(-1));
            await DrainAsync(run.Id);
            await StoreMarkAsync(null, s.EntryId, Approve, answered);
            (await SignalAsync(s.EntryId)).Should().Be(1);
            await DrainAsync(run.Id);

            await _harness.MakeDueAsync(run.Id);
            await DrainAsync(run.Id);
            (await _harness.LoadRunAsync(run.Id)).Actions[1].Status.Should().Be(AttemptStatus.Parked, "the first answer is the first wait's");
            await ExpireAsync(run.Id);
            await DrainAsync(run.Id);

            var between = await _harness.LoadRunAsync(run.Id);
            between.Actions[1].Outputs.Should().Contain("result", "TimedOut");

            await _harness.MakeDueAsync(run.Id);
            await DrainAsync(run.Id);
            var third = await _harness.LoadRunAsync(run.Id);
            third.Actions[2].Status.Should().Be(AttemptStatus.Parked, "the only mark is the answer the first wait took. " + third.Actions[2].Error);

            await StoreMarkAsync(null, s.EntryId, Approve, DateTimeOffset.UtcNow);
            later = await SignalAsync(s.EntryId);
            await DrainAsync(run.Id);
        });

        later.Should().Be(1, "a link confirmed after the first answer ends the third wait");
        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[2].Error);
    }

    /// <summary>
    /// An earlier wait for another transition does not move the bound of a wait: only an earlier wait for the
    /// same thing does. The first wait ends at its deadline, and the second is answered at once by a mark
    /// stored before that end.
    /// </summary>
    [Fact]
    public async Task An_earlier_link_wait_for_another_transition_does_not_move_the_bound()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var first = WaitStep(LinkWait("Reject"));
            first.OnFailure = WorkflowFailurePolicy.Continue;
            run = await SeedStepsAsync(s, [first, WaitStep(LinkWait(Approve), due: false)]);
            await StoreMarkAsync(null, s.EntryId, Approve, DateTimeOffset.UtcNow);

            await DrainAsync(run.Id);
            await ExpireAsync(run.Id);
            await DrainAsync(run.Id);
            await _harness.MakeDueAsync(run.Id);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed, "the Reject wait timed out");
        done.Actions[1].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[1].Error);
        done.Actions[1].Wait!.ParkedAt.Should().BeNull("the mark was already there when the second wait began");
    }

    /// <summary>
    /// A retry of a wait step keeps the bound it had: an earlier try of the same step ended after the answer, and
    /// the answer still counts for the retry.
    /// </summary>
    [Fact]
    public async Task A_retry_of_the_same_wait_step_keeps_its_own_bound()
    {
        var s = await SubmittedEntryAsync();
        var begun = DateTimeOffset.UtcNow.AddHours(-1);
        WorkflowRun run = null!;

        await StoreMarkAsync(null, s.EntryId, Approve, begun.AddMinutes(30));
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var step = WaitStep(LinkWait(Approve));
            step.Attempts = 1;
            step.CompletedAt = begun.AddMinutes(50);
            run = await _harness.SeedRunAsync(Guid.NewGuid(), s.EntryId, [step], createdAt: begun, shape: r => r.ContentType = s.Type);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet");
    }

    /// <summary>
    /// A link confirmed at the very instant the run began counts: the bound is "at or after", so a tie is an
    /// answer. The instant is whole seconds so the stored text and the database's own precision agree.
    /// </summary>
    [Fact]
    public async Task A_link_confirmed_at_the_very_instant_the_run_began_counts()
    {
        var type = "lnk-" + Guid.NewGuid().ToString("n")[..10];
        var entry = Guid.NewGuid();
        var instant = new DateTimeOffset(DateTime.UtcNow.AddHours(-2).Date.AddHours(10), TimeSpan.Zero);
        WorkflowRun run = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await SeedTenantEntryAsync(null, type, entry);
            run = await SeedParkedAsync(null, entry, type, instant);
            await StoreMarkAsync(null, entry, Approve, instant);
            woken = await SignalAsync(entry);
        });

        woken.Should().Be(1, "a mark at the bound is at or after it");
        (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet);
    }

    /// <summary>
    /// An imported run's wait has no key, since the export blanks it. At its deadline the step is not met and the
    /// run takes OnTimeout, as it does for any wait, and does not fail on a missing key.
    /// </summary>
    [Fact]
    public async Task A_wait_with_no_key_is_not_met_at_its_deadline_and_takes_OnTimeout()
    {
        var type = "lnk-" + Guid.NewGuid().ToString("n")[..10];
        var entry = Guid.NewGuid();
        var address = $"link-{Guid.NewGuid():N}@example.com";
        var wait = LinkWait(Approve);
        wait["OnTimeout"] = JsonSerializer.Serialize(new[]
        {
            new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
        });
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await SeedTenantEntryAsync(null, type, entry);
            run = await SeedParkedAsync(null, entry, type, DateTimeOffset.UtcNow.AddHours(-1), wait: wait);

            await using (var session = _harness.Store.LightweightSession())
            {
                var stored = (await session.LoadAsync<WorkflowRun>(run.Id, Ct))!;
                stored.Actions[0].Wait!.Key = null!;
                stored.Actions[0].Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
                stored.ParkedKey = null;
                stored.NextDueAt = stored.Actions[0].Wait!.Deadline;
                session.Update(stored);
                await session.SaveChangesAsync(Ct);
            }

            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "TimedOut");
        _links.Services.GetRequiredService<RecordingEmailService>().Messages.Should().Contain(m => m.To == address, "the OnTimeout branch ran");
    }

    // ---- links off ----------------------------------------------------------------------------------

    [Fact]
    public async Task With_action_links_off_the_step_fails_for_good_with_the_reason()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(s, LinkWait(Approve));
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        done.Actions[0].Error.Should().Be(ActionLinkWaitTrigger.LinksOff);
        done.Actions[0].Attempts.Should().Be(1, "the same setting fails the same way on a retry");
        done.Actions[0].Wait.Should().BeNull();
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(0, "a Wait that fails halts the run");
    }

    [Fact]
    public async Task A_workflow_with_a_link_wait_saves_with_a_warning_when_links_are_off_and_not_when_they_are_on()
    {
        var s = await SubmittedEntryAsync();
        var author = await QueryKit.ActorAsync(_harness.Store, Ct, (s.Type, null));
        var workflow = LinkWorkflow(s.Type, LinkWait(Approve, timeout: "24h"));

        var (validation, errors, status) = await CheckAsync(fixture.Services, author, workflow);

        status.Should().Be(200, string.Join(" ", errors ?? []));
        validation.Warnings.Should().NotBeEmpty();
        validation.Warnings.Should().Contain(w => w.Message.Contains("not turned on"));
        validation.Warnings.Should().NotContain(w => w.Message.Contains("longer than"));

        var (onValidation, _, onStatus) = await CheckAsync(_links.Services, author, workflow);
        onStatus.Should().Be(200);
        onValidation.Warnings.Should().NotContain(w => w.Message.Contains("not turned on"));
    }

    [Fact]
    public async Task A_timeout_longer_than_a_link_lives_warns_and_still_saves()
    {
        var workflow = LinkWorkflow("ticket", LinkWait(Approve, timeout: "7d"));

        using var scope = _links.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(workflow, Ct);

        result.IsValid.Should().BeTrue(string.Join(" ", result.Errors.Select(e => e.Message)));
        result.Warnings.Should().Contain(w => w.Message.Contains("longer than the 72 hours a link lives"));

        workflow.Actions[0].Parameters["Timeout"] = "72h";
        var shorter = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(workflow, Ct);
        shorter.Warnings.Should().NotContain(w => w.Message.Contains("longer than"));
    }

    // ---- who may know, and what they are told -----------------------------------------------------

    /// <summary>
    /// The reader of the type who is the user the run acts as may wait, and a user who may not read it gets the
    /// one answer, whether the transition is declared or not and whether the entry is the run's own or another.
    /// A transition the type does not declare, and a type with no lifecycle, get the same answer.
    /// </summary>
    [Fact]
    public async Task A_transition_the_run_may_not_know_gets_one_answer_for_every_reason()
    {
        var s = await SubmittedEntryAsync();
        var plain = await StorePlainTypeAsync();
        var reader = await QueryKit.ActorAsync(_harness.Store, Ct, (s.Type, null), (plain.Type, null));
        var nobody = await StoreUserAsync();

        var asReader = await OpenAsync(Context(s, Approve, reader));
        asReader.Problem.Should().BeNull();
        asReader.Key.Should().Be(ActionLinkWaitTrigger.KeyOf(s.EntryId));
        asReader.Expect.Should().Be(Approve);

        var lower = await OpenAsync(Context(s, Approve.ToLowerInvariant(), reader));
        lower.Expect.Should().Be(Approve, "the wait holds the name the type declares, whatever case the step wrote");

        var answers = new[]
        {
            await OpenAsync(Context(s, Approve, nobody)),
            await OpenAsync(Context(s, "Nope", reader)),
            await OpenAsync(Context(s, "Nope", nobody)),
            await OpenAsync(Context(plain, Approve, reader)),
        };

        answers.Select(a => a.Problem).Should().OnlyContain(p => p == ActionLinkWaitTrigger.NotATransition);
        answers.Should().HaveCount(4);
    }

    [Fact]
    public async Task A_target_that_is_missing_of_another_type_or_unreadable_gets_the_one_answer_for_a_target()
    {
        var s = await SubmittedEntryAsync();
        var home = await StorePlainTypeAsync();
        var reader = await QueryKit.ActorAsync(_harness.Store, Ct, (s.Type, null), (home.Type, null));
        var nobody = await StoreUserAsync();

        var answers = new[]
        {
            await OpenAsync(Context(home, Approve, nobody, target: s)),
            await OpenAsync(Context(home, Approve, reader, target: new Setup(s.Type, Guid.NewGuid(), s.Reviewer))),
            await OpenAsync(Context(home, Approve, reader, target: new Setup("not-" + s.Type, s.EntryId, s.Reviewer))),
        };

        answers.Select(a => a.Problem).Should().OnlyContain(p => p == WaitTargets.NotAnEntry);
        (await OpenAsync(Context(home, Approve, reader, target: s))).Problem.Should().BeNull();
    }

    /// <summary>
    /// A user the run acts as is held to the read right on the type of the entry the wait is for: a reader of
    /// that type is let through, and a user who reads another type, or none, gets the one answer.
    /// </summary>
    [Fact]
    public async Task A_user_the_run_acts_as_is_held_to_the_read_right_on_the_entry_type()
    {
        var s = await SubmittedEntryAsync();
        var item = await SubmittedEntryAsync();
        var readerOfItem = await QueryKit.ActorAsync(_harness.Store, Ct, (item.Type, null));
        var readerOfOther = await QueryKit.ActorAsync(_harness.Store, Ct, (s.Type, null));
        var nobody = await StoreUserAsync();

        (await OpenAsync(Context(item, Approve, readerOfItem))).Problem.Should().BeNull();
        (await OpenAsync(Context(item, Approve, readerOfOther))).Problem.Should().Be(ActionLinkWaitTrigger.NotATransition);
        (await OpenAsync(Context(item, Approve, nobody))).Problem.Should().Be(ActionLinkWaitTrigger.NotATransition);
        (await OpenAsync(Context(item, Approve, runAs: null))).Problem.Should().BeNull("a run no one acts as is judged at save");
    }

    /// <summary>
    /// A real ForEach over two entries stages one run of a workflow whose step waits for a link. Each run is for
    /// its own item, acts as the parent's user, parks on its own key, and a link for one item ends only its run.
    /// </summary>
    [Fact]
    public async Task A_ForEach_over_two_entries_parks_a_link_wait_for_each_item_and_a_link_for_one_ends_only_its_run()
    {
        var flow = new ForEachFlow(fixture);
        var one = flow.Student("one");
        var two = flow.Student("two");
        one.LifecycleState = "Submitted";
        two.LifecycleState = "Submitted";
        await flow.SeedStudentsAsync(null, one, two);
        await using (var session = _harness.Store.LightweightSession())
        {
            var type = await session.Query<ContentTypeDefinition>().FirstAsync(d => d.Name == flow.Students, Ct);
            type.Lifecycle = Review();
            session.Store(type);
            await session.SaveChangesAsync(Ct);
        }

        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync(w => w.Actions = [new WorkflowAction { Type = "Wait", Parameters = LinkWait(Approve) }]);
        var parentEntry = await flow.ParentEntryAsync();
        var actor = await RunnerOfAsync(flow.Students);
        var parentWorkflow = await flow.Harness.StoreWorkflowAsync();
        List<WorkflowRun> staged = [];

        try
        {
            await _harness.WithHostedRunnerPausedAsync(async () =>
            {
                var parent = await flow.Harness.SeedRunAsync(parentWorkflow, parentEntry, [flow.Step()], shape: r =>
                {
                    r.TriggerEvent = WorkflowEvents.Created;
                    r.TriggeringEventSequence = 0;
                    r.RunAsUserId = actor;
                });
                await DrainAsync(parent.Id);
                var fanned = await _harness.LoadRunAsync(parent.Id);
                fanned.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, fanned.Actions[0].Error);

                staged = await flow.StagedAsync();
                staged.Should().HaveCount(2);
                await DrainAsync([.. staged.Select(r => r.Id)]);

                foreach (var run in staged)
                {
                    var parked = await _harness.LoadRunAsync(run.Id);
                    parked.Status.Should().Be(RunStatus.Parked, parked.Actions[0].Error);
                    parked.RunAsUserId.Should().Be(actor);
                    parked.ParkedKey.Should().Be(ActionLinkWaitTrigger.KeyOf(parked.ContentId));
                }

                _marked.Add((null, one.Id));
                _marked.Add((null, two.Id));
                await StoreMarkAsync(null, one.Id, Approve, DateTimeOffset.UtcNow);
                (await SignalAsync(one.Id)).Should().Be(1);
                await DrainAsync(staged.Single(r => r.ContentId == one.Id).Id);
            });

            (await _harness.LoadRunAsync(staged.Single(r => r.ContentId == one.Id).Id)).Status.Should().Be(RunStatus.Succeeded);
            (await _harness.LoadRunAsync(staged.Single(r => r.ContentId == two.Id).Id)).Status.Should().Be(RunStatus.Parked);
        }
        finally
        {
            await using var session = _harness.Store.LightweightSession();
            session.DeleteWhere<WorkflowRun>(r => r.WorkflowDefinitionId == flow.TargetId);
            await session.SaveChangesAsync(CancellationToken.None);
            await flow.Harness.RemoveSeededAsync();
        }
    }

    [Fact]
    public async Task A_run_with_no_entry_and_a_context_with_no_start_time_are_refused()
    {
        var clock = new WorkflowContext
        {
            Parameters = LinkWait(Approve),
            Content = new Content { Id = Guid.Empty, ContentType = "ticket" },
            TriggerEvent = WorkflowEvents.Schedule,
            RunStartedAt = DateTimeOffset.UtcNow,
        };
        (await OpenAsync(clock)).Problem.Should().Be("This run has no entry, so Target has to name one.");

        var s = await SubmittedEntryAsync();
        var noStart = Context(s, Approve, runAs: null, startedAt: false);
        (await OpenAsync(noStart)).Problem.Should().Contain("no start time");
    }

    // ---- save ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Save_refuses_a_missing_Transition_a_placeholder_and_a_scheduled_workflow_with_no_Target()
    {
        (await ErrorsAsync(WaitWorkflow(new() { ["Until"] = "ActionLink", ["Timeout"] = "1h" })))
            .Should().Contain(e => e.Contains("Transition is required"));
        (await ErrorsAsync(WaitWorkflow(LinkWait("{{data.Next}}"))))
            .Should().Contain(e => e.Contains("not a placeholder"));
        (await ErrorsAsync(WaitWorkflow(LinkWait(new string('x', ActionLinkWaitTrigger.MaxTransitionLength + 1)))))
            .Should().Contain(e => e.Contains("at most"));
        (await ErrorsAsync(WaitWorkflow(LinkWait(Approve)))).Should().BeEmpty();

        var clock = WaitWorkflow(LinkWait(Approve));
        clock.TriggerEvent = WorkflowEvents.Schedule;
        clock.Schedule = "0 9 * * *";
        (await ErrorsAsync(clock)).Should().Contain(e => e.Contains("ActionLink") && e.Contains("has to name one in Target"));

        clock.Actions[0].Parameters["Target"] = Guid.NewGuid().ToString();
        clock.Actions[0].Parameters["ContentType"] = "ticket";
        (await ErrorsAsync(clock)).Should().NotContain(e => e.Contains("has to name one in Target"));
    }

    [Fact]
    public async Task A_link_wait_inside_a_branch_is_refused_at_save()
    {
        var branch = JsonSerializer.Serialize(new[] { new { Type = "Wait", Parameters = LinkWait(Approve) } });
        var workflow = new WorkflowDefinition
        {
            Name = $"branch-{Guid.NewGuid():N}"[..20],
            TriggerContentType = "ticket",
            TriggerEvent = WorkflowEvents.Created,
            Actions =
            [
                new WorkflowAction
                {
                    Type = "Conditional",
                    Parameters = new() { ["Condition"] = "true", ["ThenActions"] = branch },
                },
            ],
        };

        (await ErrorsAsync(workflow)).Should().Contain(e => e.Contains("A Wait cannot be inside a branch"));
    }

    /// <summary>
    /// A saver who may read the type may wait on its links. One who may not is refused with the one sentence,
    /// and the type that does not exist gets the same sentence, so the save does not say which types exist.
    /// </summary>
    [Fact]
    public async Task A_saver_who_may_not_read_the_type_cannot_save_a_link_wait_and_a_missing_type_gets_the_same_answer()
    {
        var s = await SubmittedEntryAsync();
        var reader = await QueryKit.ActorAsync(_harness.Store, Ct, (s.Type, null));
        var nobody = await StoreUserAsync();
        var missing = "nosuchtype" + Guid.NewGuid().ToString("n")[..8];

        (await MissingAsync(reader, LinkWorkflow(s.Type, LinkWait(Approve)))).Should().BeEmpty();

        var hidden = await MissingAsync(nobody, LinkWorkflow(s.Type, LinkWait(Approve)));
        var absent = await MissingAsync(nobody, LinkWorkflow(missing, LinkWait(Approve)));
        hidden.Should().ContainSingle().Which.Should().Be($"You cannot read '{s.Type}' entries, so you cannot save a workflow that waits on one.");
        absent.Should().ContainSingle().Which.Should().Be($"You cannot read '{missing}' entries, so you cannot save a workflow that waits on one.");

        var another = LinkWait(Approve);
        another["Target"] = s.EntryId.ToString();
        another["ContentType"] = s.Type;
        (await MissingAsync(reader, LinkWorkflow("ticket", another))).Should().BeEmpty();
        (await MissingAsync(nobody, LinkWorkflow("ticket", another))).Should().ContainSingle().Which.Should().Contain($"You cannot read '{s.Type}' entries");
    }

    [Fact]
    public async Task A_config_apply_refuses_a_link_wait_with_no_Transition_and_stores_one_that_names_it()
    {
        var callers = new BarakoCMS.Tests.Features.Config.ConfigCallers(fixture);
        var tenant = await callers.TenantAsync();
        var type = "order" + Guid.NewGuid().ToString("n")[..10];
        await callers.StoreInTenantAsync(tenant, BarakoCMS.Tests.Features.Config.ConfigCallers.Type(type, ("When", "datetime")));
        var client = await callers.SuperAdminAsync(tenant);
        var refusedName = "link-no-" + Guid.NewGuid().ToString("n")[..8];
        var takenName = "link-ok-" + Guid.NewGuid().ToString("n")[..8];

        object Workflow(Dictionary<string, string> wait) => new
        {
            triggerContentTypes = new[] { type },
            triggerEvents = new[] { "Created" },
            actions = new[] { new { type = "Wait", parameters = wait } },
        };

        var (refused, refusedBody) = await BarakoCMS.Tests.Features.Config.ConfigCallers.ApplyAsync(client, new
        {
            version = 1,
            workflows = new Dictionary<string, object> { [refusedName] = Workflow(new() { ["Until"] = "ActionLink", ["Timeout"] = "1h" }) },
        });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refusedBody.ToString());
        refusedBody.ToString().Should().Contain(refusedName).And.Contain("Transition is required");

        var (taken, takenBody) = await BarakoCMS.Tests.Features.Config.ConfigCallers.ApplyAsync(client, new
        {
            version = 1,
            workflows = new Dictionary<string, object> { [takenName] = Workflow(LinkWait(Approve)) },
        });
        taken.StatusCode.Should().Be(HttpStatusCode.OK, takenBody.ToString());
        (await callers.InTenantAsync(tenant, q => q.Query<WorkflowDefinition>().AnyAsync(w => w.Name == takenName, Ct))).Should().BeTrue();
    }

    // ---- tenants, the bound, a restart ------------------------------------------------------------

    [Fact]
    public async Task A_link_used_in_another_tenant_does_not_count()
    {
        var type = "lnk-" + Guid.NewGuid().ToString("n")[..10];
        var entry = Guid.NewGuid();
        var other = $"lnk-{Guid.NewGuid():N}"[..20];
        var began = DateTimeOffset.UtcNow.AddHours(-1);
        WorkflowRun here = null!;
        int elsewhere = -1, inTenant = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            // The same entry id in both tenants, and the link confirmed in the other one only.
            await SeedTenantEntryAsync(null, type, entry);
            await SeedTenantEntryAsync(other, type, entry);
            here = await SeedParkedAsync(null, entry, type, began);
            await StoreMarkAsync(other, entry, Approve, DateTimeOffset.UtcNow);

            elsewhere = await SignalAsync(entry);
            (await _harness.LoadRunAsync(here.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            await StoreMarkAsync(null, entry, Approve, DateTimeOffset.UtcNow);
            inTenant = await SignalAsync(entry);
        });

        elsewhere.Should().Be(0, "the mark is another tenant's");
        inTenant.Should().Be(1, "the same mark in this tenant counts");
    }

    [Fact]
    public async Task A_link_wait_counts_in_the_tenants_waiting_bound()
    {
        var s = await SubmittedEntryAsync();
        var already = await ParkedCountAsync();
        var runner = LinkRunner(new() { [WorkflowWaitLimits.MaxWaitingRunsKey] = (already + 1).ToString() });
        WorkflowRun first = null!, second = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            first = await SeedAsync(s, LinkWait(Approve));
            second = await SeedAsync(s, LinkWait(Approve));

            for (var polls = 0; polls < 200 && await IsOpenAsync(first.Id, second.Id) && await runner.RunOnceAsync(Ct); polls++)
            {
            }
        });

        var all = new[] { await _harness.LoadRunAsync(first.Id), await _harness.LoadRunAsync(second.Id) };
        all.Count(r => r.Status == RunStatus.Parked).Should().Be(1, "one of the two fits under the bound");
        var refused = all.Single(r => r.Status != RunStatus.Parked).Actions[0];
        refused.Error.Should().Contain("runs waiting");
        refused.Wait.Should().BeNull("a refused park stores no wait");
    }

    /// <summary>
    /// Two nodes signal one wait: the first resumes the run and the second finds it resumed. The mark is stored
    /// by hand, so no event exists for the daemon to project first and the count is the same on every run.
    /// </summary>
    [Fact]
    public async Task A_second_node_signalling_the_same_wait_finds_it_already_resumed()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;
        int first = -1, second = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));
            await StoreMarkAsync(null, s.EntryId, Approve, DateTimeOffset.UtcNow);

            first = await SignalAsync(s.EntryId, _links.Services);
            second = await SignalAsync(s.EntryId);

            await DrainAsync(run.Id);
        });

        first.Should().Be(1, "the node reads the run's start from the database");
        second.Should().Be(0, "the other node finds the run already resumed");
        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    // ---- what is served, kept and erased ----------------------------------------------------------

    /// <summary>
    /// The run view serves a parked link wait as it serves the other kinds: kind, description, expect, deadline and
    /// when it parked. The run's own entry id is served as every run's <c>contentId</c> is. The wait's key, which here
    /// holds another entry's id, its start and the step's parameters are not, so the other entry's id is nowhere in it.
    /// </summary>
    [Fact]
    public async Task The_run_view_serves_the_wait_and_not_the_key_the_start_or_the_watched_entry_id()
    {
        var s = await SubmittedEntryAsync();
        var watched = await SameTypeEntryAsync(s);
        var admin = await _harness.AdminAsync();
        var wait = LinkWait(Approve);
        wait["Target"] = watched.ToString();
        wait["ContentType"] = s.Type;
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () => run = await ParkAsync(s, wait));

        var stored = await _harness.LoadRunAsync(run.Id);
        var baseline = stored.Actions[0].Wait!.Baseline!;
        stored.Actions[0].Wait!.Key.Should().Be(ActionLinkWaitTrigger.KeyOf(watched), "the stored wait holds the key that the view must not serve");
        var body = await (await admin.GetAsync($"/api/workflow-runs/{run.Id}", Ct)).Content.ReadAsStringAsync(Ct);

        body.Should().Contain(s.EntryId.ToString(), "every run view serves the run's own entry as contentId");
        body.Should().NotContain("link:");
        body.Should().NotContain(watched.ToString("N")).And.NotContain(watched.ToString());
        body.ToLowerInvariant().Should().NotContain("baseline").And.NotContain("answeredat");
        using var doc = JsonDocument.Parse(body);
        var served = doc.RootElement.GetProperty("actions")[0].GetProperty("wait");
        served.GetProperty("kind").GetString().Should().Be("ActionLink");
        served.GetProperty("expect").GetString().Should().Be(Approve);
        var names = served.EnumerateObject().Select(p => p.Name).ToList();
        names.Should().NotBeEmpty();
        names.Should().BeSubsetOf(["kind", "description", "expect", "deadline", "parkedAt", "resumedBy", "resumedAt", "answer", "poll"], "a link wait serves what every wait serves");

        // The baseline is the run's start, which the run view serves as createdAt, so its text can equal a served time
        // to the tick on a clock that has 100 ns ticks. It is asked of the values that are not times.
        var times = new[] { "deadline", "parkedAt", "resumedAt" };
        foreach (var property in served.EnumerateObject().Where(p => !times.Contains(p.Name)))
        {
            property.Value.GetRawText().Should().NotContain(baseline, $"the wait's {property.Name} is not where its start is kept");
        }
    }

    /// <summary>
    /// A real confirmation of a link whose token the test holds, with the wait parked, the signal sent and the
    /// run finished: the token and the link's id are in no log line of the host the link was confirmed on (message,
    /// properties or exception), in the stored run, or in the run view. A control line logged through that host
    /// is asserted to reach the capture first, so a capture that sees nothing cannot pass it. Serilog's minimum level
    /// (Information) applies before the capture, so a Debug line is not seen.
    /// </summary>
    [Fact]
    public async Task The_token_and_the_link_id_are_in_no_log_line_no_stored_run_and_no_run_view()
    {
        var s = await SubmittedEntryAsync();
        var admin = await _harness.AdminAsync();
        var token = Token(s, Approve);
        var linkId = UseKey(token);
        WorkflowRun run = null!;
        var control = $"link wait control {Guid.NewGuid():N}";
        _links.Services.GetRequiredService<ILogger<WorkflowLinkWaitTests>>().LogWarning("{Control}", control);

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));

            var version = await VersionAsync(s.EntryId);
            (await Client().PostAsJsonAsync($"/api/public/action-links/{token}", new { }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
            await ProjectSinceAsync(s.EntryId, version);
            await SignalAsync(s.EntryId);
            await DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        var view = await (await admin.GetAsync($"/api/workflow-runs/{run.Id}", Ct)).Content.ReadAsStringAsync(Ct);

        var lines = Logs.Lines;
        lines.Should().Contain(l => l.Contains(control, StringComparison.Ordinal), "the capture sees what the host logs");
        lines.Should().NotContain(l => l.Contains(token, StringComparison.Ordinal) || l.Contains(linkId, StringComparison.OrdinalIgnoreCase));
        JsonSerializer.Serialize(done).Should().NotContain(token).And.NotContain(linkId);
        view.Should().NotContain(token).And.NotContain(linkId);
    }

    /// <summary>
    /// A fence on the source, not a test of behaviour (the one above is that): the trigger is built with no
    /// logger and has no call that reads or issues a token.
    /// </summary>
    [Fact]
    public async Task The_wait_trigger_source_has_no_logger_and_no_call_that_reads_or_issues_a_token()
    {
        var source = await File.ReadAllTextAsync(
            Path.Combine(RepoPaths.Root, "barakoCMS", "Features", "Workflows", "ActionLinkWaitTrigger.cs"), Ct);

        source.Should().NotContain("ILogger").And.NotContain("Logger").And.NotContain(".Read(").And.NotContain(".Issue(");
        typeof(ActionLinkWaitTrigger).GetConstructors().Single().GetParameters()
            .Select(p => p.ParameterType).Should().NotContain(typeof(ILogger));
    }

    [Fact]
    public async Task The_baseline_is_gone_when_the_step_ends_and_is_blanked_in_the_export()
    {
        var s = await SubmittedEntryAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));
            var parked = await _harness.LoadRunAsync(run.Id);
            parked.Actions[0].Wait!.Baseline.Should().NotBeNullOrEmpty();

            var node = JsonSerializer.SerializeToNode(parked)!.AsObject();
            TenantExportRedactors.WorkflowRun(node).Should().Contain("Actions.Wait.Baseline").And.Contain("Actions.Wait.Key");
            node["Actions"]![0]!["Wait"]!["Kind"]!.GetValue<string>().Should().Be("ActionLink");

            var before = await VersionAsync(s.EntryId);
            (await ConfirmAsync(s, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
            await ProjectSinceAsync(s.EntryId, before);
            await DrainAsync(run.Id);
        });

        var ended = await _harness.LoadRunAsync(run.Id);
        ended.Actions[0].Wait!.Baseline.Should().BeNull();
        ended.Actions[0].Wait!.AnsweredAt.Should().NotBeNull("the step keeps the time of the answer it took");

        var exported = JsonSerializer.SerializeToNode(ended)!.AsObject();
        TenantExportRedactors.WorkflowRun(exported).Should().Contain("Actions.Wait.AnsweredAt");
        exported["Actions"]![0]!["Wait"]!["AnsweredAt"].Should().BeNull("the export blanks it with the key and the start");
        exported["Actions"]![0]!["Wait"]!["ResumedAt"].Should().NotBeNull("the end of the wait is the run's own history");
    }

    /// <summary>
    /// The run of the erased entry, a run of another entry that waits for a link on it (parked on its key,
    /// or resumed and waiting to be called again) lose the baseline, and the marks of the entry's links go.
    /// A run waiting on another entry keeps its baseline, and so do that entry's marks.
    /// </summary>
    [Fact]
    public async Task The_erasure_of_an_entry_reaches_the_waits_on_its_links_and_removes_its_marks()
    {
        var tenant = $"era-{Guid.NewGuid():N}"[..20];
        var type = "lnk-" + Guid.NewGuid().ToString("n")[..10];
        var erased = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        var began = DateTimeOffset.UtcNow.AddHours(-1);

        var own = await SeedParkedAsync(tenant, erased, type, began);
        var parked = await SeedParkedAsync(tenant, Guid.NewGuid(), type, began, waitsOn: erased);
        var resumed = await SeedParkedAsync(tenant, Guid.NewGuid(), type, began, waitsOn: erased);
        var bystander = await SeedParkedAsync(tenant, Guid.NewGuid(), type, began, waitsOn: elsewhere);
        await OpenResumedAsync(tenant, resumed.Id);
        await StoreMarkAsync(tenant, erased, Approve, DateTimeOffset.UtcNow);
        await StoreMarkAsync(tenant, elsewhere, Approve, DateTimeOffset.UtcNow);

        await using (var look = _harness.Store.QuerySession(tenant))
        {
            (await look.LoadAsync<WorkflowRun>(resumed.Id, Ct))!.ParkedKey.Should().BeNull("the run is resumed and not parked");
        }

        await using (var session = _harness.Store.LightweightSession(tenant))
        {
            await new WorkflowErasureCascade().QueueAsync(session, erased, type, Ct);
            session.PendingChanges.AllChangedFor<WorkflowRun>().Select(r => r.Id).Should()
                .BeEquivalentTo([own.Id, parked.Id, resumed.Id]);
            await session.SaveChangesAsync(Ct);
        }

        await using var read = _harness.Store.QuerySession(tenant);
        foreach (var run in new[] { own, parked, resumed })
        {
            (await read.LoadAsync<WorkflowRun>(run.Id, Ct))!.Actions[0].Wait!.Baseline.Should().BeNull("the run is of the erased entry or waits on its links");
        }

        (await read.LoadAsync<WorkflowRun>(bystander.Id, Ct))!.Actions[0].Wait!.Baseline.Should().NotBeNullOrEmpty("it waits on another entry");
        (await read.Query<ActionLinkUse>().Where(u => u.ContentId == erased).ToListAsync(Ct)).Should().BeEmpty();
        (await read.Query<ActionLinkUse>().Where(u => u.ContentId == elsewhere).ToListAsync(Ct)).Should().HaveCount(1);
    }

    /// <summary>
    /// The time a link for the erased entry was confirmed goes with the start the erasure clears, on the entry's own
    /// runs and on the open runs that wait on its links. A wait of the same run on another entry keeps its own, which
    /// is the floor a later wait on that entry needs, and a run that waits only on another entry is not touched.
    /// </summary>
    [Fact]
    public async Task The_erasure_of_an_entry_clears_the_answer_time_of_the_waits_on_it_and_keeps_the_others()
    {
        var tenant = $"era-{Guid.NewGuid():N}"[..20];
        var type = "lnk-" + Guid.NewGuid().ToString("n")[..10];
        var erased = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        var answered = DateTimeOffset.UtcNow.AddMinutes(-30);

        WorkflowActionAttempt ParkedOn(Guid on)
        {
            var step = WaitStep(LinkWait(Approve), due: false);
            step.Status = AttemptStatus.Parked;
            step.Attempts = 1;
            step.Wait = new WorkflowWait
            {
                Kind = ActionLinkWaitTrigger.KindName,
                Key = ActionLinkWaitTrigger.KeyOf(on),
                Expect = Approve,
                Baseline = answered.AddMinutes(1).ToString("O", CultureInfo.InvariantCulture),
                Description = "a link to be answered",
                Deadline = DateTimeOffset.UtcNow.AddHours(2),
                ParkedAt = DateTimeOffset.UtcNow,
            };
            return step;
        }

        Task<WorkflowRun> SeedInTenantAsync(Guid entry, params WorkflowActionAttempt[] steps) =>
            _harness.SeedRunAsync(Guid.NewGuid(), entry, steps, createdAt: answered.AddHours(-1), shape: r => r.ContentType = type, tenant: tenant);

        var own = await SeedInTenantAsync(erased, Ended(erased, answered), Ended(elsewhere, answered), ParkedOn(erased));
        var waiting = await SeedInTenantAsync(Guid.NewGuid(), Ended(erased, answered), ParkedOn(erased));
        var bystander = await SeedInTenantAsync(Guid.NewGuid(), Ended(elsewhere, answered), ParkedOn(elsewhere));

        await using (var session = _harness.Store.LightweightSession(tenant))
        {
            await new WorkflowErasureCascade().QueueAsync(session, erased, type, Ct);
            await session.SaveChangesAsync(Ct);
        }

        await using var read = _harness.Store.QuerySession(tenant);
        var ownAfter = (await read.LoadAsync<WorkflowRun>(own.Id, Ct))!;
        ownAfter.Actions[0].Wait!.AnsweredAt.Should().BeNull("the wait was on the erased entry");
        ownAfter.Actions[1].Wait!.AnsweredAt.Should().Be(answered, "the wait was on another entry");
        ownAfter.Actions[2].Wait!.Baseline.Should().BeNull();
        ownAfter.Actions[0].Wait!.Key.Should().Be(ActionLinkWaitTrigger.KeyOf(erased), "a run keeps the key of its wait, as the erasure does for every wait");
        ownAfter.Actions[0].Wait!.ResumedAt.Should().NotBeNull("the end of the wait is the run's own history");

        (await read.LoadAsync<WorkflowRun>(waiting.Id, Ct))!.Actions[0].Wait!.AnsweredAt.Should().BeNull("the run waits on the erased entry's links");
        (await read.LoadAsync<WorkflowRun>(bystander.Id, Ct))!.Actions[0].Wait!.AnsweredAt.Should().Be(answered, "it waits on another entry");
    }

    /// <summary>A link wait of the run that ended met, with the time of the answer it took.</summary>
    private static WorkflowActionAttempt Ended(Guid entry, DateTimeOffset answered)
    {
        var step = WaitStep(LinkWait(Approve));
        step.Status = AttemptStatus.Succeeded;
        step.Attempts = 1;
        step.CompletedAt = answered.AddMinutes(1);
        step.Wait = new WorkflowWait
        {
            Kind = ActionLinkWaitTrigger.KindName,
            Key = ActionLinkWaitTrigger.KeyOf(entry),
            Expect = Approve,
            Description = "a link to be answered",
            Deadline = answered.AddHours(1),
            ParkedAt = answered.AddMinutes(-20),
            ResumedBy = WorkflowResume.ConditionMet,
            ResumedAt = answered.AddMinutes(1),
            AnsweredAt = answered,
        };
        return step;
    }

    /// <summary>
    /// A mark with no entry or no transition, as one stored before the columns were kept is, spends its link
    /// as it always did and never matches a wait. The gate does not read the columns.
    /// </summary>
    [Fact]
    public async Task An_old_mark_with_no_entry_still_blocks_its_link_and_never_matches_a_wait()
    {
        var s = await SubmittedEntryAsync();
        var spent = Token(s, Approve);
        var fresh = Token(s, Approve);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(s, LinkWait(Approve));

            await using (var session = _harness.Store.LightweightSession())
            {
                session.Store(new ActionLinkUse { Key = UseKey(spent), ConsumedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
                await session.SaveChangesAsync(Ct);
            }

            (await SignalAsync(s.EntryId)).Should().Be(0, "a mark with no entry answers no wait");
        });

        (await Client().GetAsync($"/api/public/action-links/{spent}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Client().GetAsync($"/api/public/action-links/{fresh}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);
    }

    [Fact]
    public async Task A_confirmed_link_stores_its_entry_and_transition_and_a_refused_one_stores_nothing()
    {
        var s = await SubmittedEntryAsync();

        var withoutNote = await ConfirmAsync(s, "Reject");
        withoutNote.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the transition needs a reason");
        (await MarksOfAsync(s.EntryId)).Should().BeEmpty("a refused move leaves the link usable");

        var confirmed = await ConfirmAsync(s, "Reject", new { data = new { RejectionReason = "no receipt" } });
        confirmed.StatusCode.Should().Be(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync(Ct));

        var marks = await MarksOfAsync(s.EntryId);
        marks.Should().ContainSingle();
        marks[0].Transition.Should().Be("Reject");
        marks[0].ContentId.Should().Be(s.EntryId);
    }

    // ---- the registry and the lists ---------------------------------------------------------------

    [Fact]
    public async Task The_actions_list_names_the_Transition_parameter_of_Wait()
    {
        var admin = await _harness.AdminAsync();

        var body = await (await admin.GetAsync("/api/workflows/actions", Ct)).Content.ReadAsStringAsync(Ct);
        using var doc = JsonDocument.Parse(body);
        var wait = doc.RootElement.EnumerateArray().Single(a => a.GetProperty("type").GetString() == "Wait");

        var optional = wait.GetProperty("optionalParameters").EnumerateArray().Select(p => p.GetString()).ToList();
        optional.Should().NotBeEmpty();
        optional.Should().Contain(["State", "Field", "Equals", "Transition", "Target", "ContentType", "OnTimeout"]);
    }

    // ---- helpers ------------------------------------------------------------------------------------

    /// <summary>Every event the links host logs, with its properties and exception, one line each.</summary>
    private sealed class LinkLogs : ILogEventSink
    {
        private readonly List<string> _lines = [];

        public List<string> Lines
        {
            get { lock (_lines) { return [.. _lines]; } }
        }

        public void Emit(LogEvent logEvent)
        {
            var properties = string.Join(" ", logEvent.Properties.Select(p => $"{p.Key}={p.Value}"));
            var line = $"{logEvent.RenderMessage()} {properties} {logEvent.Exception}";
            lock (_lines)
            {
                _lines.Add(line);
            }
        }
    }

    private sealed record Setup(string Type, Guid EntryId, User Reviewer);

    private static LifecycleDefinition Review() => new()
    {
        States = ["Draft", "Submitted", "Approved", "Rejected"],
        InitialState = "Draft",
        Transitions =
        [
            new StateTransition { Name = "Submit", From = "Draft", To = "Submitted" },
            new StateTransition { Name = Approve, From = "Submitted", To = "Approved" },
            new StateTransition { Name = "Reject", From = "Submitted", To = "Rejected", RequiredFields = ["RejectionReason"] },
            new StateTransition { Name = "Reopen", From = "Approved", To = "Submitted" },
        ],
    };

    /// <summary>A type with a lifecycle, an entry in Submitted, and a reviewer who may approve and reject it.</summary>
    /// <remarks>
    /// The entry's stream holds its creation and no transition, so the daemon, which the runner pause does not stop,
    /// has nothing to signal a link wait with: a test that counts what its own signal resumed owns the order.
    /// </remarks>
    private async Task<Setup> SubmittedEntryAsync()
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        var type = "lnk" + Guid.NewGuid().ToString("n")[..8];
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = "Claim",
            Fields =
            [
                new() { Name = "Title", DisplayName = "Title", Type = "string" },
                new() { Name = "RejectionReason", DisplayName = "Rejection reason", Type = "string" },
            ],
            Lifecycle = Review(),
        });

        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"Role_{Guid.NewGuid():n}",
            Permissions =
            [
                new ContentTypePermission
                {
                    ContentTypeSlug = type,
                    Read = new PermissionRule { Enabled = true },
                    Transitions = new(StringComparer.OrdinalIgnoreCase)
                    {
                        [Approve] = new PermissionRule { Enabled = true },
                        ["Reject"] = new PermissionRule { Enabled = true },
                    },
                },
            ],
        };
        var reviewer = new User
        {
            Id = Guid.NewGuid(),
            Username = $"lnk_{Guid.NewGuid():n}",
            Email = $"lnk_{Guid.NewGuid():n}@example.com",
            RoleIds = [role.Id],
        };
        var entry = new Content
        {
            Id = Guid.NewGuid(),
            ContentType = type,
            Data = new Dictionary<string, object> { ["Title"] = "a claim" },
            CreatedBy = Guid.NewGuid(),
            LifecycleState = "Submitted",
        };
        session.Store(role);
        session.Store(reviewer);
        session.Store(entry);
        session.Events.StartStream<Content>(
            entry.Id,
            new ContentCreated(
                entry.Id, type, entry.Data, ContentStatus.Draft, entry.CreatedBy, "a claim",
                SensitivityLevel.Public, DateTime.UtcNow));
        await session.SaveChangesAsync(Ct);

        _marked.Add((null, entry.Id));
        return new Setup(type, entry.Id, reviewer);
    }

    /// <summary>Another entry of the setup's type, in Submitted, stored with no event.</summary>
    private async Task<Guid> SameTypeEntryAsync(Setup s)
    {
        await using var session = _harness.Store.LightweightSession();
        var entry = new Content
        {
            Id = Guid.NewGuid(),
            ContentType = s.Type,
            Data = new Dictionary<string, object> { ["Title"] = "another claim" },
            CreatedBy = Guid.NewGuid(),
            LifecycleState = "Submitted",
        };
        session.Store(entry);
        await session.SaveChangesAsync(Ct);
        _marked.Add((null, entry.Id));
        return entry.Id;
    }

    /// <summary>Writes the entry's Title on the stored document, with no event, so the next step reads it.</summary>
    private async Task SetTitleAsync(Guid entry, string title)
    {
        await using var session = _harness.Store.LightweightSession();
        var content = (await session.LoadAsync<Content>(entry, Ct))!;
        content.Data["Title"] = title;
        session.Update(content);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>A link wait for Approve on the setup's own entry, written one of the ways a step can name it.</summary>
    private static Dictionary<string, string> Spelled(Setup s, string how)
    {
        var wait = LinkWait(Approve);
        switch (how)
        {
            case "none":
                break;
            case "subject":
                wait["Target"] = "subject";
                break;
            case "id":
                wait["Target"] = s.EntryId.ToString();
                wait["ContentType"] = s.Type;
                break;
            case "upper-n":
                wait["Target"] = s.EntryId.ToString("N").ToUpperInvariant();
                wait["ContentType"] = s.Type.ToUpperInvariant();
                break;
            case "placeholder":
                wait["Target"] = "{{id}}";
                wait["ContentType"] = s.Type;
                break;
            case "type-only":
                wait["ContentType"] = s.Type;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }

        return wait;
    }

    /// <summary>The instant to the whole second, so the stored text and the database's own precision agree.</summary>
    private static DateTimeOffset WholeSecond(DateTimeOffset at) =>
        new(at.UtcDateTime.Ticks - at.UtcDateTime.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

    /// <summary>A user who reads the type and may run workflows, which a ForEach that acts as them needs.</summary>
    private async Task<Guid> RunnerOfAsync(string type)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = "lr" + Guid.NewGuid().ToString("n")[..10],
            SystemCapabilities = [SystemCapabilities.RunWorkflows],
            Permissions = [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true } }],
        };
        var user = new User { Id = Guid.NewGuid(), Username = role.Name, Email = role.Name + "@example.com", RoleIds = [role.Id] };

        await using var session = _harness.Store.LightweightSession();
        session.Store(role);
        session.Store(user);
        await session.SaveChangesAsync(Ct);
        return user.Id;
    }

    /// <summary>A type that declares no lifecycle, and an entry of it.</summary>
    private async Task<Setup> StorePlainTypeAsync()
    {
        var type = "plain" + Guid.NewGuid().ToString("n")[..8];
        var entry = Guid.NewGuid();
        await SeedTenantEntryAsync(null, type, entry);
        return new Setup(type, entry, new User());
    }

    private async Task SeedTenantEntryAsync(string? tenant, string type, Guid entry)
    {
        await using var session = tenant is null ? _harness.Store.LightweightSession() : _harness.Store.LightweightSession(tenant);
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields = [new() { Name = "Title", DisplayName = "Title", Type = "string" }],
        });
        session.Store(new Content { Id = entry, ContentType = type, Status = ContentStatus.Published, Data = new() { ["Title"] = "t" } });
        await session.SaveChangesAsync(Ct);
        _marked.Add((tenant, entry));
    }

    private static Dictionary<string, string> LinkWait(string transition, string timeout = "2h") =>
        new() { ["Until"] = "ActionLink", ["Transition"] = transition, ["Timeout"] = timeout };

    private static WorkflowDefinition WaitWorkflow(Dictionary<string, string> parameters) => LinkWorkflow("ticket", parameters);

    private static WorkflowDefinition LinkWorkflow(string type, Dictionary<string, string> parameters) => new()
    {
        Name = $"link-{Guid.NewGuid():N}"[..20],
        TriggerContentType = type,
        TriggerEvent = WorkflowEvents.Created,
        Actions = [new WorkflowAction { Type = "Wait", Parameters = parameters }],
    };

    private HttpClient Client()
    {
        var n = Interlocked.Increment(ref _ip);
        var client = _links.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"198.52.{100 + n / 250}.{1 + n % 250}");
        return client;
    }

    private string Token(Setup s, string transition, DateTimeOffset? now = null)
    {
        using var scope = _links.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<ActionLinkTokenIssuer>()
            .Issue(s.EntryId, transition, s.Reviewer.Id, "Submitted", now ?? DateTimeOffset.UtcNow);
        token.Should().NotBeNullOrEmpty();
        return token!;
    }

    private string UseKey(string token)
    {
        using var scope = _links.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ActionLinkTokenIssuer>().Read(token, DateTimeOffset.UtcNow)!.Id.ToString("N");
    }

    /// <summary>Confirms a fresh link for the transition through the public route.</summary>
    private async Task<HttpResponseMessage> ConfirmAsync(Setup s, string transition, object? body = null) =>
        await Client().PostAsJsonAsync($"/api/public/action-links/{Token(s, transition)}", body ?? new { }, Ct);

    private async Task<List<ActionLinkUse>> MarksOfAsync(Guid entry)
    {
        await using var session = _harness.Store.QuerySession();
        return [.. await session.Query<ActionLinkUse>().Where(u => u.ContentId == entry).ToListAsync(Ct)];
    }

    private async Task StoreMarkAsync(string? tenant, Guid entry, string transition, DateTimeOffset at)
    {
        await using var session = tenant is null ? _harness.Store.LightweightSession() : _harness.Store.LightweightSession(tenant);
        session.Store(new ActionLinkUse
        {
            Key = Guid.NewGuid().ToString("N"),
            ConsumedAt = at,
            ExpiresAt = at.AddHours(72),
            ContentId = entry,
            Transition = transition,
        });
        await session.SaveChangesAsync(Ct);
        _marked.Add((tenant, entry));
    }

    private async Task TransitionAsync(Guid entry, string transition, Dictionary<string, object>? data = null)
    {
        using var scope = fixture.Services.CreateScope();
        var content = (await scope.ServiceProvider.GetRequiredService<IDocumentSession>().LoadAsync<Content>(entry, Ct))!;

        var result = await scope.ServiceProvider.GetRequiredService<IContentTransitioner>().TransitionAsync(
            content, transition, ContentTransitionActor.ForSystem("test"),
            new ContentTransitionOptions { SkipPermissionChecks = true, Data = data }, Ct);

        result.Outcome.Should().Be(ContentTransitionOutcome.Transitioned, result.Errors.FirstOrDefault());
    }

    private async Task<long> VersionAsync(Guid entry)
    {
        using var scope = fixture.Services.CreateScope();
        var state = await scope.ServiceProvider.GetRequiredService<IQuerySession>().Events.FetchStreamStateAsync(entry, Ct);
        return state?.Version ?? 0;
    }

    /// <summary>
    /// Hands the transition events the entry's stream gained since <paramref name="version"/> to the projection,
    /// as the daemon does. Returns how many there were.
    /// </summary>
    private async Task<int> ProjectSinceAsync(Guid entry, long version)
    {
        IReadOnlyList<IEvent> events;
        using (var scope = fixture.Services.CreateScope())
        {
            events = await scope.ServiceProvider.GetRequiredService<IQuerySession>().Events.FetchStreamAsync(entry, token: Ct);
        }

        var projection = new WorkflowProjection(fixture.Services);
        await using var ops = _harness.Store.LightweightSession();
        var counted = 0;

        foreach (var e in events.Where(e => e.Version > version))
        {
            if (e is IEvent<ContentTransitioned> moved)
            {
                await projection.Project(moved, ops, Ct);
                counted++;
            }
        }

        return counted;
    }

    private async Task<int> SignalAsync(Guid entry, IServiceProvider? services = null)
    {
        using var scope = (services ?? fixture.Services).CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
            .SignalAsync(ActionLinkWaitTrigger.KindName, ActionLinkWaitTrigger.KeyOf(entry), null, DateTimeOffset.UtcNow, Ct);
    }

    private async Task<WorkflowResume?> ResumedByAsync(Guid runId) => (await _harness.LoadRunAsync(runId)).Actions[0].Wait?.ResumedBy;

    /// <summary>A runner of the test's own, on the host that has links on.</summary>
    private WorkflowRunner LinkRunner(Dictionary<string, string>? settings = null)
    {
        var services = _links.Services;
        IConfiguration config = services.GetRequiredService<IConfiguration>();
        if (settings is not null)
        {
            config = new ConfigurationBuilder()
                .AddConfiguration(config)
                .AddInMemoryCollection(settings.ToDictionary(p => p.Key, p => (string?)p.Value))
                .Build();
        }

        return new WorkflowRunner(
            services, services.GetRequiredService<ILogger<WorkflowRunner>>(), config,
            services.GetRequiredService<barakoCMS.Features.Workflows.WorkflowMetrics>());
    }

    /// <summary>Runs the test's own runs until none is due.</summary>
    private async Task DrainAsync(params Guid[] runs)
    {
        var runner = LinkRunner();
        for (var polls = 0; polls < 200 && await AnyDueAsync(runs); polls++)
        {
            await runner.RunOnceAsync(Ct);
        }

        (await AnyDueAsync(runs)).Should().BeFalse("the runner took the runs this test seeded");
    }

    private async Task<bool> AnyDueAsync(Guid[] runs)
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>()
            .Where(WorkflowExecutors.DueFor(WorkflowExecutors.BuiltIn, DateTimeOffset.UtcNow))
            .Where(r => r.Id.IsOneOf(runs))
            .AnyAsync(Ct);
    }

    private async Task<bool> IsOpenAsync(params Guid[] runs)
    {
        foreach (var id in runs)
        {
            if ((await _harness.LoadRunAsync(id)).Status is RunStatus.Pending or RunStatus.Running)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<WorkflowRun> SeedAsync(Setup s, Dictionary<string, string> wait, Action<WorkflowRun>? shape = null) =>
        await SeedStepsAsync(s, [WaitStep(wait), WorkflowStopHarness.Waiting(due: true)], shape);

    /// <summary>A Wait step as the queue makes one: it halts the run when it fails, unless the author said otherwise.</summary>
    private static WorkflowActionAttempt WaitStep(Dictionary<string, string> wait, bool due = true)
    {
        var step = WorkflowStopHarness.Waiting("Wait", due);
        step.Parameters = new(wait);
        step.Capture = ["result"];
        step.OnFailure = WorkflowFailurePolicy.Halt;
        return step;
    }

    private async Task<WorkflowRun> SeedStepsAsync(Setup s, IReadOnlyList<WorkflowActionAttempt> steps, Action<WorkflowRun>? shape = null) =>
        await _harness.SeedRunAsync(
            Guid.NewGuid(), s.EntryId, steps, shape: r =>
            {
                r.ContentType = s.Type;
                shape?.Invoke(r);
            });

    /// <summary>Seeds a run of the wait and then the counting step on the entry, and drains it until it parks.</summary>
    private async Task<WorkflowRun> ParkAsync(Setup s, Dictionary<string, string> wait)
    {
        var run = await SeedAsync(s, wait);
        await DrainAsync(run.Id);

        var parked = await _harness.LoadRunAsync(run.Id);
        parked.Status.Should().Be(RunStatus.Parked, parked.Actions[0].Error);
        return parked;
    }

    /// <summary>A parked run of the link wait that began at the moment given, as the runner leaves one, in a tenant of the test's choosing.</summary>
    private async Task<WorkflowRun> SeedParkedAsync(
        string? tenant, Guid entry, string type, DateTimeOffset began, Guid? waitsOn = null, Dictionary<string, string>? wait = null)
    {
        var step = WaitStep(wait ?? LinkWait(Approve), due: false);
        step.Status = AttemptStatus.Parked;
        step.Attempts = 1;
        step.Wait = new WorkflowWait
        {
            Kind = ActionLinkWaitTrigger.KindName,
            Key = ActionLinkWaitTrigger.KeyOf(waitsOn ?? entry),
            Expect = Approve,
            Baseline = began.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            Description = "a link to be answered",
            Deadline = DateTimeOffset.UtcNow.AddHours(2),
            ParkedAt = DateTimeOffset.UtcNow,
        };

        return await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [step], createdAt: began, shape: r => r.ContentType = type, tenant: tenant);
    }

    /// <summary>Resumes the run's wait at its deadline and leaves the attempt waiting to be called again, an hour out so no runner takes it.</summary>
    private async Task OpenResumedAsync(string tenant, Guid runId)
    {
        await using var session = _harness.Store.LightweightSession(tenant);
        var stored = (await session.LoadAsync<WorkflowRun>(runId, Ct))!;
        stored.Actions[0].Wait!.ResumedBy = WorkflowResume.TimedOut;
        stored.Actions[0].Wait!.ResumedAt = DateTimeOffset.UtcNow;
        stored.Actions[0].Status = AttemptStatus.Pending;
        stored.Actions[0].NextAttemptAt = WorkflowStopHarness.ParkedUntil;
        stored.Recompute();
        session.Update(stored);
        await session.SaveChangesAsync(Ct);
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

    private async Task<int> ParkedCountAsync()
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked, Ct);
    }

    /// <summary>
    /// A context for the wait on the subject entry (or on <paramref name="target"/> when given), as the user
    /// the run acts as, if any.
    /// </summary>
    private static WorkflowContext Context(Setup subject, string transition, Guid? runAs, Setup? target = null, bool startedAt = true)
    {
        var parameters = LinkWait(transition);
        if (target is not null)
        {
            parameters["Target"] = target.EntryId.ToString();
            parameters["ContentType"] = target.Type;
        }

        return new WorkflowContext
        {
            Parameters = parameters,
            Content = new Content { Id = subject.EntryId, ContentType = subject.Type },
            TriggerEvent = WorkflowEvents.Updated,
            RunAs = runAs,
            RunStartedAt = startedAt ? DateTimeOffset.UtcNow : null,
        };
    }

    private async Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context)
    {
        using var scope = _links.Services.CreateScope();
        var trigger = scope.ServiceProvider.GetServices<IWorkflowWaitTrigger>().OfType<ActionLinkWaitTrigger>().Single();
        return await trigger.OpenAsync(context, Ct);
    }

    private async Task<Guid> StoreUserAsync(params Guid[] roleIds)
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Store(new User { Id = id, Username = $"link-{id:n}", Email = $"link-{id:n}@example.com", RoleIds = [.. roleIds] });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<List<string>> MissingAsync(Guid author, WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", author.ToString())], "test"));
        return await WorkflowSaveRights.MissingAsync(
            sp.GetRequiredService<IDocumentSession>(), sp.GetRequiredService<IPermissionResolver>(),
            sp.GetRequiredService<IWorkflowPluginRegistry>(), principal, workflow, Ct,
            sp.GetRequiredService<ISensitivityService>());
    }

    /// <summary>What the save route answers this workflow with, as the host given has it set up.</summary>
    private async Task<(WorkflowValidationResult Validation, List<string>? Errors, int Status)> CheckAsync(
        IServiceProvider host, Guid author, WorkflowDefinition workflow)
    {
        using var scope = host.CreateScope();
        var sp = scope.ServiceProvider;
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", author.ToString())], "test"));
        return await WorkflowSave.CheckAsync(
            sp.GetRequiredService<IDocumentSession>(), sp.GetRequiredService<IWorkflowSchemaValidator>(),
            sp.GetRequiredService<IPermissionResolver>(), sp.GetRequiredService<IWorkflowPluginRegistry>(),
            principal, workflow, Ct, sp.GetRequiredService<ISensitivityService>());
    }

    private async Task<List<string>> ErrorsAsync(WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(workflow, Ct);
        return [.. result.Errors.Select(e => $"{e.Field}: {e.Message}")];
    }
}
