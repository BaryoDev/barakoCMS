using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Features.Workflows;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Decisions;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1203, slice 2: a Decision step makes a task for a user or a role, parks the run, and carries
/// on with the steps of the option the assignee picks, or of OnTimeout when nobody does. The answer and
/// the deadline share one claim, so the run goes on once.
/// </summary>
/// <remarks>
/// Every run is seeded and driven by a runner of the test's own with the fixture's hosted runner
/// stopped, as the Wait tests do, and the deadline is moved into the past on the stored run. The
/// branches send an email to an address of their own, so "that branch ran once" is read off the
/// recording mail service.
/// </remarks>
[Collection("Integration1")]
public class WorkflowDecisionTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Approve = "approve";
    private const string Reject = "reject";

    private readonly WorkflowStopHarness _harness = new(fixture);

    private sealed record Parked(WorkflowRun Run, Guid TaskId, string TaskType);

    private sealed record Caller(Guid Id, HttpClient Client);

    // ---- The step ----

    [Fact]
    public async Task A_decision_makes_a_task_parks_the_run_and_resumes_once_on_the_answer_running_only_that_branch()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        var (approved, rejected) = (Address(), Address());
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p["AssigneeRole"] = RoleName(role);
                p["Branch.approve"] = EmailBranch(approved);
                p["Branch.reject"] = EmailBranch(rejected);
            });

            var run = await _harness.LoadRunAsync(parked.Run.Id);
            run.Status.Should().Be(RunStatus.Parked);
            run.ParkedKey.Should().Be(parked.TaskId.ToString("N"));
            run.Actions[0].Wait!.Kind.Should().Be("Decision");
            run.Actions[0].Wait!.Assignee.Should().Be("role:" + role.ToString("N"), "the role is stored by id, found by name once");
            run.Actions[0].Wait!.Nonce.Should().NotBeNullOrEmpty();
            run.Actions[0].Wait!.Title.Should().Be("Approve the refund");
            WorkflowStopHarness.TimesRun(run.Actions[1]).Should().Be(0, "nothing after a waiting step is offered");

            var task = await LoadTaskAsync(parked.TaskId);
            task.ContentType.Should().Be(parked.TaskType);
            task.SourceRunId.Should().Be(run.Id);
            task.Data["DecisionState"].ToString().Should().Be("Open");
            task.Data["Title"].ToString().Should().Be("Approve the refund");

            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);

            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(parked.Run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("option", Approve).And.Contain("result", "ConditionMet");
        fixture.Email.Messages.Count(m => m.To == approved).Should().Be(1);
        fixture.Email.Messages.Count(m => m.To == rejected).Should().Be(0, "the other branch does not run");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);

        var answered = await LoadTaskAsync(parked.TaskId);
        answered.Data["DecisionState"].ToString().Should().Be("Answered");
        answered.Data["Answer"].ToString().Should().Be(Approve);
        (await _harness.AuditOfAsync("workflow.decision.answered", parked.TaskId)).Should().ContainSingle();
    }

    [Fact]
    public async Task An_option_with_no_branch_just_continues()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));
            (await AnswerAsync(member.Client, parked.TaskId, Reject)).StatusCode.Should().Be(HttpStatusCode.OK);
            await _harness.DrainAsync(parked.Run.Id);
        });

        var done = await _harness.LoadRunAsync(parked.Run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("option", Reject);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task Two_answers_at_once_from_two_nodes_resume_the_run_once()
    {
        var (role, _) = await StoreRoleAsync();
        var first = await CallerAsync(role);
        var secondHost = fixture.WithWebHostBuilder(_ => { });
        var second = await CallerAsync(secondHost, role);
        var (approved, rejected) = (Address(), Address());
        Parked parked = null!;
        HttpResponseMessage[] answers = [];

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p["AssigneeRole"] = RoleName(role);
                p["Branch.approve"] = EmailBranch(approved);
                p["Branch.reject"] = EmailBranch(rejected);
            });

            answers = await Task.WhenAll(
                AnswerAsync(first.Client, parked.TaskId, Approve),
                AnswerAsync(second.Client, parked.TaskId, Reject));
            await _harness.DrainAsync(parked.Run.Id);
        });

        answers.Select(a => a.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);

        var done = await _harness.LoadRunAsync(parked.Run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        (fixture.Email.Messages.Count(m => m.To == approved) + fixture.Email.Messages.Count(m => m.To == rejected))
            .Should().Be(1, "one branch ran, once");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
        (await _harness.AuditOfAsync("workflow.decision.answered", parked.TaskId)).Should().ContainSingle();
    }

    [Fact]
    public async Task The_same_user_sending_the_same_answer_again_gets_200_and_nothing_changes()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        var other = await CallerAsync(role);
        var address = Address();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p["AssigneeRole"] = RoleName(role);
                p["Branch.approve"] = EmailBranch(address);
            });

            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK, "a retry after a lost response is harmless");
            (await AnswerAsync(member.Client, parked.TaskId, Reject)).StatusCode.Should().Be(HttpStatusCode.Conflict, "another option is another answer");
            (await AnswerAsync(other.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Conflict, "another user's answer is not a repeat");
            await _harness.DrainAsync(parked.Run.Id);
        });

        fixture.Email.Messages.Count(m => m.To == address).Should().Be(1);
        (await _harness.AuditOfAsync("workflow.decision.answered", parked.TaskId)).Should().ContainSingle();
    }

    // ---- The deadline ----

    [Fact]
    public async Task The_deadline_runs_onTimeout_and_marks_the_task()
    {
        var (role, _) = await StoreRoleAsync();
        var address = Address();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p["AssigneeRole"] = RoleName(role);
                p["OnTimeout"] = EmailBranch(address);
            });
            await ExpireAsync(parked.Run.Id);
            await _harness.DrainAsync(parked.Run.Id);
        });

        var done = await _harness.LoadRunAsync(parked.Run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("option", "").And.Contain("result", "TimedOut");
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
        fixture.Email.Messages.Count(m => m.To == address).Should().Be(1);
        (await LoadTaskAsync(parked.TaskId)).Data["DecisionState"].ToString().Should().Be("TimedOut");
    }

    [Fact]
    public async Task A_deadline_with_no_onTimeout_fails_the_step_and_halts_the_run()
    {
        var (role, _) = await StoreRoleAsync();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role), queued: true);
            parked.Run.Actions[0].OnFailure.Should().Be(WorkflowFailurePolicy.Halt);
            await ExpireAsync(parked.Run.Id);
            await _harness.DrainAsync(parked.Run.Id);
        });

        var done = await _harness.LoadRunAsync(parked.Run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        done.Actions[0].Error.Should().Contain("timed out");
        done.Actions[1].Status.Should().Be(AttemptStatus.Skipped);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(0, "approve, then send, must not send without an answer");
    }

    [Fact]
    public async Task An_answer_after_the_deadline_is_refused_before_and_after_the_runner_claimed_it_and_the_timeout_runs_once()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        var (late, timeout) = (Address(), Address());
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p["AssigneeRole"] = RoleName(role);
                p["Branch.approve"] = EmailBranch(late);
                p["OnTimeout"] = EmailBranch(timeout);
            });
            await ExpireAsync(parked.Run.Id);

            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Conflict, "the deadline passed, whether or not the runner has claimed it");
            (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull("a refused answer changes nothing");

            await _harness.DrainAsync(parked.Run.Id);
            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        });

        fixture.Email.Messages.Count(m => m.To == late).Should().Be(0);
        fixture.Email.Messages.Count(m => m.To == timeout).Should().Be(1);
        (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
    }

    // ---- Who may answer ----

    [Fact]
    public async Task Only_the_named_user_or_a_holder_of_the_named_role_may_answer()
    {
        var (role, _) = await StoreRoleAsync();
        var (otherRole, _) = await StoreRoleAsync();
        var holder = await CallerAsync(role);
        var wrongRole = await CallerAsync(otherRole);
        var nobody = await CallerAsync();
        var apiKey = await CallerAsync([role], new Dictionary<string, string> { ["auth_method"] = "apikey" });
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));

            foreach (var refused in new[] { wrongRole, nobody, apiKey })
            {
                (await AnswerAsync(refused.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull("none of them changed anything");

            (await AnswerAsync(holder.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
        });
    }

    /// <summary>
    /// A blocked user's token is refused by the session epoch check once the epoch is read, so the route's own
    /// check is reached with the epoch cached as unrevoked: it is seeded, the user is blocked, and the answer is
    /// refused by the route.
    /// </summary>
    [Fact]
    public async Task A_user_blocked_after_the_decision_parked_is_refused_with_403()
    {
        var (role, _) = await StoreRoleAsync();
        var holder = await CallerAsync(role);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));
            // The epoch is cached as "nothing has revoked this user", set here for good so the test does not
            // depend on the 30 second cache outlasting it. The key is the one SessionEpochService reads.
            fixture.Services.GetRequiredService<IMemoryCache>().Set<DateTime?>(
                $"session-epoch:{holder.Id}", null, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1), Size = 1 });

            await using (var session = _harness.Store.LightweightSession())
            {
                var user = (await session.LoadAsync<User>(holder.Id, Ct))!;
                user.BlockedAt = DateTime.UtcNow;
                session.Store(user);
                await session.SaveChangesAsync(Ct);
            }

            (await AnswerAsync(holder.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();
        });
    }

    [Fact]
    public async Task A_named_user_may_answer_and_another_user_may_not()
    {
        var user = await CallerAsync();
        var other = await CallerAsync();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeUser"] = user.Id.ToString());

            (await AnswerAsync(other.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await AnswerAsync(user.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
        });
    }

    [Fact]
    public async Task A_role_removed_after_the_decision_parked_closes_the_door_at_once()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));
            await SetRolesAsync(member.Id);

            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();
        });
    }

    [Fact]
    public async Task A_decision_for_a_user_who_does_not_exist_or_a_role_nobody_made_fails_for_good()
    {
        Parked ghost = null!;
        Parked noRole = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            ghost = await ParkAsync(p => p["AssigneeUser"] = Guid.NewGuid().ToString(), expectParked: false);
            noRole = await ParkAsync(p => p["AssigneeRole"] = "no-such-role-" + Guid.NewGuid().ToString("n"), expectParked: false);
        });

        foreach (var run in new[] { ghost, noRole })
        {
            var done = await _harness.LoadRunAsync(run.Run.Id);
            done.Actions[0].Status.Should().Be(AttemptStatus.Failed);
            done.Actions[0].Retryable.Should().BeFalse();
        }
    }

    // ---- What the answer is checked against ----

    [Fact]
    public async Task The_option_is_checked_against_the_stored_options_and_the_refusal_names_the_allowed_ids()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));

            var unknown = await AnswerAsync(member.Client, parked.TaskId, "branch.approve");
            unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            var other = await AnswerAsync(member.Client, parked.TaskId, "maybe");
            other.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await other.Content.ReadAsStringAsync(Ct)).Should().Contain(Approve).And.Contain(Reject);

            (await AnswerAsync(member.Client, parked.TaskId, "Approve")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "ids are lower case");
            (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();
        });
    }

    [Fact]
    public async Task Editing_the_task_entry_changes_neither_who_may_answer_nor_which_options_exist()
    {
        var (role, _) = await StoreRoleAsync();
        var (intruderRole, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        var intruder = await CallerAsync(intruderRole);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));

            await EditTaskAsync(parked.TaskId, task =>
            {
                task.Data["Assignee"] = RoleName(intruderRole);
                task.Data["Options"] = JsonSerializer.Serialize(new[] { new { id = "hack", label = "Hack" } });
                task.Data["DecisionState"] = "Open";
            });

            (await AnswerAsync(intruder.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await AnswerAsync(member.Client, parked.TaskId, "hack")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            await EditTaskAsync(parked.TaskId, task => task.SourceRunId = Guid.NewGuid());
            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the run holds no decision for that task");
            (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();

            await EditTaskAsync(parked.TaskId, task => task.SourceRunId = parked.Run.Id);
            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
        });
    }

    [Fact]
    public async Task A_task_entry_that_is_no_decision_answers_404()
    {
        var member = await CallerAsync();
        var entry = await _harness.StoreContentAsync();

        (await AnswerAsync(member.Client, entry, Approve)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AnswerAsync(member.Client, Guid.NewGuid(), Approve)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---- The role is an id ----

    [Fact]
    public async Task A_role_renamed_after_the_park_still_lets_its_holders_answer_and_a_new_role_with_the_old_name_does_not()
    {
        var (role, oldName) = await StoreRoleAsync();
        var holder = await CallerAsync(role);
        var (impostor, _) = await StoreRoleAsync();
        var squatter = await CallerAsync(impostor);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = oldName);

            await RenameRoleAsync(role, "Renamed-" + Guid.NewGuid().ToString("n")[..8]);
            await RenameRoleAsync(impostor, oldName);

            (await AnswerAsync(squatter.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "the name is not who may answer");
            (await ListAsync(squatter.Client)).Should().NotContain(i => i.GetProperty("taskId").GetGuid() == parked.TaskId);
            (await ListAsync(holder.Client)).Should().Contain(i => i.GetProperty("taskId").GetGuid() == parked.TaskId);
            (await AnswerAsync(holder.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
        });
    }

    [Fact]
    public async Task A_role_name_that_a_tenant_role_and_a_platform_role_share_fails_the_step_and_is_refused_at_save()
    {
        var (first, name) = await StoreRoleAsync();
        var second = Guid.NewGuid();
        await using (var session = _harness.Store.LightweightSession())
        {
            // A tenant role and a platform role may share a name: the stored name is unique only within a tenant.
            session.Store(new Role { Id = second, Name = name, IsPlatform = true });
            await session.SaveChangesAsync(Ct);
        }

        Parked parked = null!;
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = name, expectParked: false);
        });

        var run = await _harness.LoadRunAsync(parked.Run.Id);
        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Error.Should().Contain("more than one role");

        using var scope = fixture.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>();
        var workflow = new WorkflowDefinition
        {
            Name = "Ambiguous",
            TriggerContentType = "article",
            TriggerEvent = WorkflowEvents.Published,
            Actions = [new WorkflowAction { Type = "Decision", Parameters = new() { ["AssigneeRole"] = name, ["Title"] = "t", ["Options"] = OptionsJson(), ["Timeout"] = "1h" } }],
        };
        (await validator.ValidateAsync(workflow, Ct)).Errors.Should().Contain(e => e.Field == "actions[0].parameters.AssigneeRole" && e.Message.Contains("More than one role"));
        first.Should().NotBe(second);
    }

    [Fact]
    public async Task The_same_role_name_in_another_tenant_is_not_this_tenants_role()
    {
        var (role, name) = await StoreRoleAsync();
        var elsewhere = Guid.NewGuid();
        await using (var session = _harness.Store.LightweightSession())
        {
            session.Store(new Role { Id = elsewhere, Name = name, TenantSlug = "dec-other-" + Guid.NewGuid().ToString("n")[..8] });
            await session.SaveChangesAsync(Ct);
        }

        var holder = await CallerAsync(role);
        var foreignHolder = await CallerAsync(elsewhere);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = name);
            parked.Run.Actions[0].Wait!.Assignee.Should().Be("role:" + role.ToString("N"), "the other tenant's role is not reached, so the name is not ambiguous");

            (await AnswerAsync(foreignHolder.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await AnswerAsync(holder.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
        });
    }

    [Theory]
    [InlineData("AssigneeUser")]
    [InlineData("AssigneeRole")]
    public async Task A_placeholder_assignee_in_a_definition_that_skipped_the_save_check_fails_the_step(string parameter)
    {
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p.Remove("AssigneeUser");
                p.Remove("AssigneeRole");
                p[parameter] = "{{data.Owner}}";
            }, expectParked: false);
        });

        var run = await _harness.LoadRunAsync(parked.Run.Id);
        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Retryable.Should().BeFalse();
        run.Actions[0].Error.Should().Contain("never a placeholder");
        run.Actions[0].Wait.Should().BeNull();
    }

    [Fact]
    public async Task A_role_deleted_after_the_park_closes_the_door_for_everyone_and_the_run_times_out()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        var address = Address();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p["AssigneeRole"] = RoleName(role);
                p["OnTimeout"] = EmailBranch(address);
            });

            await using (var session = _harness.Store.LightweightSession())
            {
                var stored = (await session.LoadAsync<Role>(role, Ct))!;
                stored.DeletedAt = DateTime.UtcNow;
                session.Store(stored);
                await session.SaveChangesAsync(Ct);
            }

            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await ListAsync(member.Client)).Should().BeEmpty();

            await ExpireAsync(parked.Run.Id);
            await _harness.DrainAsync(parked.Run.Id);
        });

        var done = await _harness.LoadRunAsync(parked.Run.Id);
        done.Actions[0].Outputs.Should().Contain("result", "TimedOut");
        fixture.Email.Messages.Count(m => m.To == address).Should().Be(1);
    }

    [Fact]
    public async Task A_role_held_through_a_group_may_answer()
    {
        var role = Guid.NewGuid();
        var group = Guid.NewGuid();
        var name = RoleName(role);
        await using (var session = _harness.Store.LightweightSession())
        {
            session.Store(new Role { Id = role, Name = name, IsPlatform = true });
            session.Store(new UserGroup { Id = group, Name = "dec-group-" + group.ToString("n")[..8], RoleIds = [role] });
            await session.SaveChangesAsync(Ct);
        }

        var member = await CallerAsync();
        var outsider = await CallerAsync();
        await using (var session = _harness.Store.LightweightSession())
        {
            var user = (await session.LoadAsync<User>(member.Id, Ct))!;
            user.GroupIds = [group];
            session.Store(user);
            await session.SaveChangesAsync(Ct);
        }

        Parked parked = null!;
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = name);

            (await AnswerAsync(outsider.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await ListAsync(member.Client)).Should().Contain(i => i.GetProperty("taskId").GetGuid() == parked.TaskId);
            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
        });
    }

    // ---- The run cannot carry the answer out ----

    [Fact]
    public async Task A_workflow_switched_off_or_deleted_after_the_park_refuses_the_answer_and_changes_nothing()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        Parked off = null!;
        Parked gone = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            off = await ParkAsync(p => p["AssigneeRole"] = RoleName(role), queued: true);
            gone = await ParkAsync(p => p["AssigneeRole"] = RoleName(role), queued: true);

            await EditWorkflowAsync(off.Run.WorkflowDefinitionId, w => w.Enabled = false);
            await DeleteWorkflowAsync(gone.Run.WorkflowDefinitionId);

            foreach (var parked in new[] { off, gone })
            {
                var answer = await AnswerAsync(member.Client, parked.TaskId, Approve);
                answer.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await answer.Content.ReadAsStringAsync(Ct)).Should().Contain("switched off or deleted");
                (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull("a refused answer changes nothing");
            }

            (await ListAsync(member.Client)).Should().NotContain(i => i.GetProperty("taskId").GetGuid() == off.TaskId || i.GetProperty("taskId").GetGuid() == gone.TaskId);
        });
    }

    [Fact]
    public async Task An_entry_deleted_while_the_decision_waits_refuses_the_answer_as_a_step_on_it_would_be_skipped()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));

            await using (var session = _harness.Store.LightweightSession())
            {
                session.HardDelete<Content>(parked.Run.ContentId);
                await session.SaveChangesAsync(Ct);
            }

            var answer = await AnswerAsync(member.Client, parked.TaskId, Approve);
            answer.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await answer.Content.ReadAsStringAsync(Ct)).Should().Contain("no longer exists");
            (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();
        });
    }

    [Fact]
    public async Task A_tenant_at_its_cap_of_waiting_runs_is_refused_before_the_task_is_made()
    {
        var (role, _) = await StoreRoleAsync();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));

            var key = $"{Guid.NewGuid():N}-0";
            var taskId = DeterministicId.From(key);
            var settings = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [WorkflowWaitLimits.MaxWaitingRunsKey] = "1" })
                .Build();

            using var scope = fixture.Services.CreateScope();
            var services = scope.ServiceProvider;
            var action = new DecisionAction(
                services.GetRequiredService<IDocumentSession>(), services.GetRequiredService<IContentWriter>(), services,
                services.GetRequiredService<ILogger<DecisionAction>>(), settings);

            var result = await action.RunAsync(new WorkflowContext
            {
                Parameters = new Dictionary<string, string>
                {
                    ["Title"] = "Over the bound", ["Options"] = OptionsJson(), ["Timeout"] = "2h",
                    ["AssigneeRole"] = RoleName(role), ["IdempotencyKey"] = key, ["RunId"] = Guid.NewGuid().ToString(),
                },
                Content = new Content { Id = Guid.NewGuid(), ContentType = "article" },
                TriggerEvent = WorkflowEvents.Published,
            }, Ct);

            result.Succeeded.Should().BeFalse();
            result.Parked.Should().BeFalse();
            result.Error.Should().Contain("already has 1 runs waiting");
            result.Retryable.Should().BeTrue();

            await using var read = _harness.Store.QuerySession();
            (await read.LoadAsync<Content>(taskId, Ct)).Should().BeNull("no task is left open with no wait behind it");
        });
    }

    // ---- What the answer was authorised against ----

    [Fact]
    public async Task An_answer_authorised_against_an_earlier_park_does_not_resume_the_step_parked_again()
    {
        var (role, _) = await StoreRoleAsync();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));
            var seen = (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!;
            var (key, nonce, assignee) = (seen.Key, seen.Nonce, seen.Assignee);

            // The state a retry leaves: the same step parked again, with a nonce of its own and a new assignee.
            await using (var session = _harness.Store.LightweightSession())
            {
                var run = (await session.LoadAsync<WorkflowRun>(parked.Run.Id, Ct))!;
                run.Actions[0].Wait!.Nonce = Guid.NewGuid().ToString("N");
                run.Actions[0].Wait!.Assignee = DecisionAssignee.ForUser(Guid.NewGuid());
                session.Update(run);
                await session.SaveChangesAsync(Ct);
            }

            using var scope = fixture.Services.CreateScope();
            var waits = scope.ServiceProvider.GetRequiredService<WorkflowWaits>();

            (await waits.ResumeAsync(parked.Run.Id, WorkflowResume.ConditionMet,
                w => w.Kind == "Decision" && w.Key == key && w.ResumedBy is null && w.Nonce == nonce && w.Assignee == assignee, Ct))
                .Should().BeFalse("the earlier park's nonce and assignee are not the ones waiting now");
            (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();
        });
    }

    [Fact]
    public async Task A_decision_that_is_not_ready_answers_409_with_Retry_After()
    {
        var user = await CallerAsync();
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var (_, notReady) = await SeedHandBuiltAsync(TenantScopes.TenantIdFor(Tenant.DefaultSlug), user.Id, parked: false);

            var answer = await AnswerAsync(user.Client, notReady, Approve);
            answer.StatusCode.Should().Be(HttpStatusCode.Conflict);
            answer.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(1));
        });
    }

    [Fact]
    public async Task What_a_decision_stands_at_is_not_told_to_a_user_it_is_not_for()
    {
        var assignee = await CallerAsync();
        var stranger = await CallerAsync();
        var (runId, taskId) = await SeedHandBuiltAsync(TenantScopes.TenantIdFor(Tenant.DefaultSlug), assignee.Id);

        await using (var session = _harness.Store.LightweightSession())
        {
            var run = (await session.LoadAsync<WorkflowRun>(runId, Ct))!;
            run.Actions[0].Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-5);
            session.Update(run);
            await session.SaveChangesAsync(Ct);
        }

        (await AnswerAsync(stranger.Client, taskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a passed deadline is not said to anyone but the assignee");
        (await AnswerAsync(assignee.Client, taskId, Approve)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_title_on_the_wait_is_what_the_list_serves_not_the_task_entry_and_hidden_characters_are_taken_out()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p["AssigneeRole"] = RoleName(role);
                p["Title"] = "Pay \u202Eevil\u202C now\u0007";
            });

            await EditTaskAsync(parked.TaskId, task => task.Data["Title"] = "Edited by someone else");

            var item = (await ListAsync(member.Client)).Single(i => i.GetProperty("taskId").GetGuid() == parked.TaskId);
            item.GetProperty("title").GetString().Should().Be("Pay evil now");
        });
    }

    // ---- Tenants ----

    [Fact]
    public async Task The_list_holds_only_the_decisions_of_the_tenant_it_is_asked_in()
    {
        var tenantA = "dec-a-" + Guid.NewGuid().ToString("n")[..8];
        var tenantB = "dec-b-" + Guid.NewGuid().ToString("n")[..8];
        var user = await CallerAsync(tenant: tenantA);
        var (_, inA) = await SeedHandBuiltAsync(TenantScopes.TenantIdFor(tenantA), user.Id);
        var (_, inB) = await SeedHandBuiltAsync(TenantScopes.TenantIdFor(tenantB), user.Id);

        var seen = (await ListAsync(user.Client)).Select(i => i.GetProperty("taskId").GetGuid()).ToList();

        seen.Should().Contain(inA).And.NotContain(inB, "the same user is the assignee in both, and each list is of one tenant");
    }

    [Fact]
    public async Task Another_tenants_user_gets_404_for_a_task_id_and_the_run_does_not_move()
    {
        var tenantA = "dec-a-" + Guid.NewGuid().ToString("n")[..8];
        var tenantB = "dec-b-" + Guid.NewGuid().ToString("n")[..8];
        var assignee = await CallerAsync(tenant: tenantA);
        var stranger = await CallerAsync(tenant: tenantB);
        var (runId, taskId) = await SeedHandBuiltAsync(TenantScopes.TenantIdFor(tenantA), assignee.Id);

        (await AnswerAsync(stranger.Client, taskId, Approve)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await using (var read = _harness.Store.QuerySession(TenantScopes.TenantIdFor(tenantA)))
        {
            (await read.LoadAsync<WorkflowRun>(runId, Ct))!.Actions[0].Wait!.ResumedBy.Should().BeNull();
        }

        (await AnswerAsync(assignee.Client, taskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK, "the same id at its own tenant is the right one");
    }

    // ---- Things going wrong ----

    [Fact]
    public async Task A_deleted_task_answers_404_and_the_run_ends_at_its_deadline_without_failing_the_step()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        var address = Address();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p["AssigneeRole"] = RoleName(role);
                p["OnTimeout"] = EmailBranch(address);
            });

            await using (var session = _harness.Store.LightweightSession())
            {
                session.HardDelete<Content>(parked.TaskId);
                await session.SaveChangesAsync(Ct);
            }

            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            await ExpireAsync(parked.Run.Id);
            await _harness.DrainAsync(parked.Run.Id);
        });

        var done = await _harness.LoadRunAsync(parked.Run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        fixture.Email.Messages.Count(m => m.To == address).Should().Be(1);
    }

    [Fact]
    public async Task A_cancelled_run_answers_409_and_the_task_is_marked_cancelled_when_read()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        var admin = await _harness.AdminAsync();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));
            (await admin.PostAsync($"/api/workflow-runs/{parked.Run.Id}/cancel", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

            var answer = await AnswerAsync(member.Client, parked.TaskId, Approve);
            answer.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await answer.Content.ReadAsStringAsync(Ct)).Should().Contain("stopped");
        });

        (await LoadTaskAsync(parked.TaskId)).Data["DecisionState"].ToString().Should().Be("Cancelled");
        (await ListAsync(member.Client)).Should().BeEmpty("a stopped decision is not listed");
    }

    // ---- Restart, crash, retry ----

    [Fact]
    public async Task A_parked_decision_survives_a_host_restart()
    {
        var (role, _) = await StoreRoleAsync();
        var address = Address();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p =>
            {
                p["AssigneeRole"] = RoleName(role);
                p["Branch.approve"] = EmailBranch(address);
            });
        });

        var restarted = fixture.WithWebHostBuilder(_ => { });
        var member = await CallerAsync(restarted, role);
        var services = restarted.Services;
        var runner = new WorkflowRunner(
            services,
            services.GetRequiredService<ILogger<WorkflowRunner>>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<WorkflowMetrics>());

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await runner.RunOnceAsync(Ct);
            (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "not due, so a restart leaves it alone");

            (await AnswerAsync(member.Client, parked.TaskId, Approve)).StatusCode.Should().Be(HttpStatusCode.OK);
            while (await runner.RunOnceAsync(Ct))
            {
            }

            var done = await _harness.LoadRunAsync(parked.Run.Id);
            done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
            // Each host has a mail service of its own, and either host's runner may have run the branch.
            var sent = fixture.Email.Messages.Count(m => m.To == address)
                + restarted.Services.GetRequiredService<RecordingEmailService>().Messages.Count(m => m.To == address);
            sent.Should().Be(1, "the branch ran once, on whichever host");
            WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
        });
    }

    [Fact]
    public async Task A_rerun_after_a_crash_between_the_task_and_the_park_reuses_the_task_and_a_retry_opens_it_again_with_a_new_deadline()
    {
        var (role, _) = await StoreRoleAsync();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));
            var firstDeadline = (await _harness.LoadRunAsync(parked.Run.Id)).Actions[0].Wait!.Deadline;

            // The state a crash leaves: the task is stored, the park is not. A retry resets the attempt the same way.
            await using (var session = _harness.Store.LightweightSession())
            {
                var run = (await session.LoadAsync<WorkflowRun>(parked.Run.Id, Ct))!;
                run.Actions[0].Status = AttemptStatus.Pending;
                run.Actions[0].Wait = null;
                run.Actions[0].NextAttemptAt = null;
                run.Recompute();
                session.Update(run);
                await session.SaveChangesAsync(Ct);
            }

            await EditTaskAsync(parked.TaskId, task => task.Data["DecisionState"] = "TimedOut");
            await Task.Delay(50, Ct);
            await _harness.DrainAsync(parked.Run.Id);

            var again = await _harness.LoadRunAsync(parked.Run.Id);
            again.Actions[0].Status.Should().Be(AttemptStatus.Parked);
            again.Actions[0].Wait!.Key.Should().Be(parked.TaskId.ToString("N"), "the same task");
            again.Actions[0].Wait!.Deadline.Should().BeAfter(firstDeadline, "a new deadline");

            await using var read = _harness.Store.QuerySession();
            (await read.Query<Content>().CountAsync(c => c.SourceRunId == parked.Run.Id, Ct)).Should().Be(1, "no second task");
            (await LoadTaskAsync(parked.TaskId)).Data["DecisionState"].ToString().Should().Be("Open");
        });
    }

    // ---- What is served ----

    [Fact]
    public async Task The_list_holds_the_open_decisions_the_caller_may_answer_and_no_run_internals()
    {
        var (role, _) = await StoreRoleAsync();
        var (otherRole, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        var outsider = await CallerAsync(otherRole);
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));

            var items = await ListAsync(member.Client);
            var item = items.Should().ContainSingle(i => i.GetProperty("taskId").GetGuid() == parked.TaskId).Subject;
            item.GetProperty("title").GetString().Should().Be("Approve the refund");
            item.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("id").GetString()).Should().Equal(Approve, Reject);
            item.GetProperty("deadline").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UtcNow);
            item.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["taskId", "title", "options", "deadline", "workflow"]);

            (await ListAsync(outsider.Client)).Should().NotContain(i => i.GetProperty("taskId").GetGuid() == parked.TaskId);

            await AnswerAsync(member.Client, parked.TaskId, Approve);
            (await ListAsync(member.Client)).Should().NotContain(i => i.GetProperty("taskId").GetGuid() == parked.TaskId, "answered");
        });
    }

    [Fact]
    public async Task The_run_view_shows_the_answer_and_never_the_key_or_the_assignee()
    {
        var (role, _) = await StoreRoleAsync();
        var member = await CallerAsync(role);
        var admin = await _harness.AdminAsync();
        Parked parked = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            parked = await ParkAsync(p => p["AssigneeRole"] = RoleName(role));

            using var open = await RunViewAsync(admin, parked.Run.Id);
            var openWait = open.RootElement.GetProperty("wait");
            openWait.GetProperty("kind").GetString().Should().Be("Decision");
            openWait.GetProperty("description").GetString().Should().Contain(RoleName(role));
            (!openWait.TryGetProperty("answer", out var none) || none.ValueKind == JsonValueKind.Null).Should().BeTrue("nothing is answered yet");

            await AnswerAsync(member.Client, parked.TaskId, Approve);
            await _harness.DrainAsync(parked.Run.Id);
        });

        using var done = await RunViewAsync(admin, parked.Run.Id);
        var wait = done.RootElement.GetProperty("actions")[0].GetProperty("wait");
        wait.GetProperty("answer").GetString().Should().Be(Approve);
        wait.EnumerateObject().Select(p => p.Name.ToLowerInvariant()).Should().NotContain(["key", "assignee", "received", "by"]);
        wait.GetRawText().Should().NotContain(member.Id.ToString()).And.NotContain(parked.TaskId.ToString("N"));
    }

    [Fact]
    public async Task The_actions_list_names_the_decision_step()
    {
        var admin = await _harness.AdminAsync();
        using var doc = JsonDocument.Parse(await admin.GetStringAsync("/api/workflows/actions", Ct));

        var decision = doc.RootElement.EnumerateArray().Single(a => a.GetProperty("type").GetString() == "Decision");
        decision.GetProperty("group").GetString().Should().Be("Flow");
        decision.GetProperty("requiredParameters").EnumerateArray().Select(p => p.GetString()).Should().BeEquivalentTo(["Title", "Options", "Timeout"]);
    }

    // ---- Helpers ----

    private static string Address() => $"decision-{Guid.NewGuid():N}@example.com";

    private static string RoleName(Guid role) => "Approvers-" + role.ToString("n")[..12];

    private static string EmailBranch(string address) => JsonSerializer.Serialize(new[]
    {
        new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
    });

    private static string OptionsJson() =>
        JsonSerializer.Serialize(new[] { new { id = Approve, label = "Approve" }, new { id = Reject, label = "Reject" } });

    private Task<HttpResponseMessage> AnswerAsync(HttpClient client, Guid taskId, string option) =>
        client.PostAsJsonAsync($"/api/workflow-decisions/{taskId}/answer", new { option }, Ct);

    private async Task<List<JsonElement>> ListAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/workflow-decisions", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return [.. doc.RootElement.GetProperty("items").EnumerateArray().Select(i => i.Clone())];
    }

    private static async Task<JsonDocument> RunViewAsync(HttpClient admin, Guid runId) =>
        JsonDocument.Parse(await admin.GetStringAsync($"/api/workflow-runs/{runId}", Ct));

    /// <summary>A role of the default tenant, with a name of its own.</summary>
    private async Task<(Guid Id, string Name)> StoreRoleAsync()
    {
        var id = Guid.NewGuid();
        await using var session = _harness.Store.LightweightSession();
        session.Store(new Role { Id = id, Name = RoleName(id), TenantSlug = Tenant.DefaultSlug });
        await session.SaveChangesAsync(Ct);
        return (id, RoleName(id));
    }

    private Task<Caller> CallerAsync(params Guid[] roles) => CallerAsync(fixture, roles);

    private Task<Caller> CallerAsync(WebApplicationFactory<Program> host, params Guid[] roles) => CallerAsync(host, roles, null);

    private Task<Caller> CallerAsync(Guid[] roles, Dictionary<string, string> claims) => CallerAsync(fixture, roles, claims);

    private Task<Caller> CallerAsync(string tenant) => CallerAsync(fixture, [], new Dictionary<string, string> { ["tenant"] = tenant }, tenant: tenant);

    private async Task<Caller> CallerAsync(
        WebApplicationFactory<Program> host, Guid[] roles, Dictionary<string, string>? claims, bool blocked = false, string? tenant = null)
    {
        var id = Guid.NewGuid();
        await using (var session = _harness.Store.LightweightSession())
        {
            session.Store(new User
            {
                Id = id,
                Username = $"decision-{id:n}",
                Email = $"decision-{id:n}@example.com",
                RoleIds = [.. roles],
                BlockedAt = blocked ? DateTime.UtcNow : null,
            });
            await session.SaveChangesAsync(Ct);
        }

        var extra = new Dictionary<string, string>(claims ?? []) { ["Username"] = $"decision-{id:n}" };
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken([], id.ToString(), extra));
        if (tenant is not null) client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        return new Caller(id, client);
    }

    private async Task RenameRoleAsync(Guid roleId, string name)
    {
        await using var session = _harness.Store.LightweightSession();
        var role = (await session.LoadAsync<Role>(roleId, Ct))!;
        role.Name = name;
        session.Store(role);
        await session.SaveChangesAsync(Ct);
    }

    private async Task EditWorkflowAsync(Guid id, Action<WorkflowDefinition> edit)
    {
        await using var session = _harness.Store.LightweightSession();
        var workflow = (await session.LoadAsync<WorkflowDefinition>(id, Ct))!;
        edit(workflow);
        session.Store(workflow);
        await session.SaveChangesAsync(Ct);
    }

    private async Task DeleteWorkflowAsync(Guid id)
    {
        await using var session = _harness.Store.LightweightSession();
        session.HardDelete<WorkflowDefinition>(id);
        await session.SaveChangesAsync(Ct);
    }

    private async Task SetRolesAsync(Guid userId, params Guid[] roles)
    {
        await using var session = _harness.Store.LightweightSession();
        var user = (await session.LoadAsync<User>(userId, Ct))!;
        user.RoleIds = [.. roles];
        session.Store(user);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<Content> LoadTaskAsync(Guid taskId)
    {
        await using var session = _harness.Store.QuerySession();
        var task = await session.LoadAsync<Content>(taskId, Ct);
        task.Should().NotBeNull();
        return task!;
    }

    private async Task EditTaskAsync(Guid taskId, Action<Content> edit)
    {
        await using var session = _harness.Store.LightweightSession();
        var task = (await session.LoadAsync<Content>(taskId, Ct))!;
        edit(task);
        session.Store(task);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>Moves the stored deadline of the run's parked step into the past.</summary>
    private async Task ExpireAsync(Guid runId)
    {
        await using var session = _harness.Store.LightweightSession();
        var run = (await session.LoadAsync<WorkflowRun>(runId, Ct))!;
        run.Actions.Single(a => a.Status == AttemptStatus.Parked).Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
        run.Recompute();
        session.Update(run);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>
    /// Seeds a run of the Decision step and then the counting step and drives it until it parks, with the
    /// hosted runner paused. A task type is stored for it so the type rule, when on, is met.
    /// </summary>
    /// <param name="queued">Queue it from a stored workflow, as an event does, so the failure policy is the definition's.</param>
    /// <param name="expectParked">Whether the run is expected to park. When not, the run is only driven.</param>
    private async Task<Parked> ParkAsync(Action<Dictionary<string, string>> shape, bool queued = false, bool expectParked = true)
    {
        var taskType = "approval-" + Guid.NewGuid().ToString("n")[..10];
        await using (var session = _harness.Store.LightweightSession())
        {
            session.Store(new ContentTypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = taskType,
                DisplayName = taskType,
                Fields = [new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" }],
            });
            await session.SaveChangesAsync(Ct);
        }

        var parameters = new Dictionary<string, string>
        {
            ["Title"] = "Approve the refund",
            ["Options"] = OptionsJson(),
            ["Timeout"] = "2h",
            ["TaskType"] = taskType,
        };
        shape(parameters);

        var entry = await _harness.StoreContentAsync();
        var run = queued ? await QueueAsync(entry, parameters) : await SeedAsync(entry, parameters);
        await _harness.DrainAsync(run.Id);

        var driven = await _harness.LoadRunAsync(run.Id);
        if (!expectParked) return new Parked(driven, Guid.Empty, taskType);

        driven.Status.Should().Be(RunStatus.Parked, driven.Actions[0].Error);
        return new Parked(driven, Guid.ParseExact(driven.Actions[0].Wait!.Key, "N"), taskType);
    }

    private async Task<WorkflowRun> SeedAsync(Guid entry, Dictionary<string, string> parameters)
    {
        var step = WorkflowStopHarness.Waiting("Decision", due: true);
        step.Parameters = parameters;
        step.Capture = ["option", "result"];

        // A stored, enabled workflow: the answer route refuses a run whose workflow is gone or switched off.
        var workflowId = await _harness.StoreWorkflowAsync(w => w.TriggerContentType = "article");
        return await _harness.SeedRunAsync(workflowId, entry, [step, WorkflowStopHarness.Waiting(due: true)]);
    }

    private async Task<WorkflowRun> QueueAsync(Guid entry, Dictionary<string, string> parameters)
    {
        var workflowId = await _harness.StoreWorkflowAsync(w =>
        {
            w.TriggerContentType = "article";
            w.Actions =
            [
                new WorkflowAction { Type = "Decision", Parameters = parameters },
                new WorkflowAction { Type = WorkflowStopHarness.Counting },
            ];
        });

        using var scope = fixture.Services.CreateScope();
        var content = (await scope.ServiceProvider.GetRequiredService<IDocumentSession>().LoadAsync<Content>(entry, Ct))!;
        await scope.ServiceProvider.GetRequiredService<IWorkflowRunQueue>()
            .EnqueueAsync(content, WorkflowEvents.Published, Random.Shared.NextInt64(1, long.MaxValue), Ct);

        return (await _harness.RunsOfAsync(workflowId)).Single();
    }

    /// <summary>A parked decision for one user, stored by hand in a tenant partition, with its task.</summary>
    private async Task<(Guid RunId, Guid TaskId)> SeedHandBuiltAsync(string martenTenant, Guid assignee, bool parked = true)
    {
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = Guid.NewGuid(),
            WorkflowName = "Hand built",
            ContentId = Guid.NewGuid(),
            ContentType = "article",
            TriggerEvent = WorkflowEvents.Published,
            TriggeringEventSequence = 1,
        };
        var attempt = new WorkflowActionAttempt
        {
            Ordinal = 0,
            ActionType = "Decision",
            IdempotencyKey = $"{run.Id:N}-0",
            Parameters = new() { ["Options"] = OptionsJson(), ["Title"] = "Hand built", ["Timeout"] = "2h" },
            Status = parked ? AttemptStatus.Parked : AttemptStatus.Pending,
            Attempts = parked ? 1 : 0,
        };
        var taskId = DeterministicId.From(attempt.IdempotencyKey);
        if (parked) attempt.Wait = new WorkflowWait
        {
            Kind = "Decision",
            Key = taskId.ToString("N"),
            Description = "a decision from a named user",
            Deadline = DateTimeOffset.UtcNow.AddHours(2),
            ParkedAt = DateTimeOffset.UtcNow,
            Assignee = DecisionAssignee.ForUser(assignee),
            Nonce = Guid.NewGuid().ToString("N"),
            Title = "Hand built",
        };
        run.Actions.Add(attempt);
        run.Recompute();

        await using var session = _harness.Store.LightweightSession(martenTenant);
        session.Store(run);
        session.Store(new WorkflowDefinition
        {
            Id = run.WorkflowDefinitionId,
            Name = "Hand built " + run.Id.ToString("N"),
            TriggerContentType = "article",
            TriggerEvent = WorkflowEvents.Published,
            Actions = [new WorkflowAction { Type = WorkflowStopHarness.Counting }],
        });
        session.Store(new Content { Id = run.ContentId, ContentType = "article", Status = ContentStatus.Published, Data = new Dictionary<string, object>() });
        session.Store(new Content
        {
            Id = taskId,
            ContentType = "Task",
            Status = ContentStatus.Draft,
            SourceRunId = run.Id,
            Data = new Dictionary<string, object> { ["Title"] = "Hand built", ["DecisionState"] = "Open" },
        });
        await session.SaveChangesAsync(Ct);
        return (run.Id, taskId);
    }
}
