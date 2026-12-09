using System.Text.Json;
using BarakoCMS.Tests.Features.Connectors;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// The ForEach step: it stages one run of another workflow for each entry a saved query finds, under
/// ids made from its own run, so a repeat of the step stages nothing again and each entry then runs,
/// retries and fails on its own.
/// </summary>
[Collection("Integration1")]
public class ForEachActionTests(IntegrationTestFixture factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(ForEachFlow Flow, Guid Parent, Content[] Students)> SeededAsync(int count = 3)
    {
        var flow = new ForEachFlow(factory);
        var students = Enumerable.Range(1, count).Select(i => flow.Student($"Student {i}")).ToArray();
        await flow.SeedStudentsAsync(null, students);
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync();
        return (flow, await flow.ParentEntryAsync(), students);
    }

    [Fact]
    public async Task Three_matching_entries_stage_three_runs_of_the_target_each_naming_its_entry()
    {
        var (flow, parent, students) = await SeededAsync();

        var run = await flow.RunParentAsync(parent, flow.Step());

        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        var staged = await flow.StagedAsync();
        staged.Should().HaveCount(3);
        staged.Select(r => r.ContentId).Should().BeEquivalentTo(students.Select(s => s.Id));
        staged.Should().OnlyContain(r => r.TriggerEvent == WorkflowEvents.Manual && r.ContentType == flow.Students && r.WorkflowName == flow.TargetName);
        run.Actions[0].Outputs.Should().Contain("matched", "3").And.Contain("staged", "3").And.Contain("existing", "0").And.Contain("skipped", "0");
        run.Actions[0].Error.Should().Contain("3 staged").And.NotContain(students[0].Id.ToString())
            .And.NotContain("matched", "the note is served with the run, and the matched count is not");
    }

    [Fact]
    public async Task Running_the_parent_step_again_stages_nothing_new_and_counts_the_runs_it_found()
    {
        var (flow, parent, _) = await SeededAsync();
        var first = await flow.RunParentAsync(parent, flow.Step());
        var before = (await flow.StagedAsync()).Select(r => r.Id).ToList();
        before.Should().HaveCount(3);

        var again = await flow.RunStepAgainAsync(first);

        again.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, again.Actions[0].Error);
        (await flow.StagedAsync()).Select(r => r.Id).Should().BeEquivalentTo(before);
        again.Actions[0].Outputs.Should().Contain("staged", "0").And.Contain("existing", "3");
    }

    [Fact]
    public async Task The_runs_a_parent_stages_are_the_ones_its_run_id_names()
    {
        var (flow, parent, students) = await SeededAsync(2);

        var run = await flow.RunParentAsync(parent, flow.Step());

        var expected = students.Select(s => ForEachAction.RunIdFor(run.Id, flow.TargetId, s.Id));
        (await flow.StagedAsync()).Select(r => r.Id).Should().BeEquivalentTo(expected);
        (await flow.StagedAsync()).Should().OnlyContain(r => r.TriggerKey == ForEachAction.TriggerKeyFor(run.Id));
    }

    [Fact]
    public async Task A_second_parent_run_stages_its_own_runs_for_the_same_entries()
    {
        var (flow, parent, _) = await SeededAsync(2);

        await flow.RunParentAsync(parent, flow.Step());
        await flow.RunParentAsync(parent, flow.Step());

        (await flow.StagedAsync()).Should().HaveCount(4, "two parent runs are two sweeps, and each entry is run once by each");
    }

    [Fact]
    public async Task Over_the_cap_the_step_fails_for_good_and_stages_nothing()
    {
        var (flow, parent, _) = await SeededAsync(3);

        var run = await flow.RunParentAsync(parent, flow.Step(cap: "2"));

        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Attempts.Should().Be(1, "a cap is not met by trying again");
        run.Actions[0].Error.Should().Contain("more than the cap of 2").And.Contain("no run was staged")
            .And.Contain("Raise Cap").And.Contain("for the next run").And.Contain("narrow the query and retry this step");
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task At_the_cap_every_entry_is_staged()
    {
        var (flow, parent, _) = await SeededAsync(3);

        var run = await flow.RunParentAsync(parent, flow.Step(cap: "3"));

        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        (await flow.StagedAsync()).Should().HaveCount(3);
        run.Actions[0].Outputs.Should().Contain("staged", "3");
    }

    [Fact]
    public async Task The_saved_querys_own_limit_does_not_cut_the_set_short()
    {
        var (flow, parent, _) = await SeededAsync(3);
        await flow.SaveQueryAsync(q => q.Limit = 1);

        var run = await flow.RunParentAsync(parent, flow.Step());

        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        (await flow.StagedAsync()).Should().HaveCount(3);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1001")]
    [InlineData("many")]
    [InlineData("{{data.Name}}")]
    public async Task A_cap_that_is_not_a_whole_number_in_range_fails_the_step_and_stages_nothing(string cap)
    {
        var (flow, parent, _) = await SeededAsync(1);

        var run = await flow.RunParentAsync(parent, flow.Step(cap: cap));

        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Error.Should().Contain("Cap must be a whole number from 1 to 1000");
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Each_staged_run_executes_and_retries_on_its_own()
    {
        var flow = new ForEachFlow(factory);
        var flaky = flow.Student("flaky", fails: 1);
        var steady = new[] { flow.Student("steady one"), flow.Student("steady two") };
        await flow.SeedStudentsAsync(null, [flaky, .. steady]);
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync();

        await flow.RunParentAndStagedAsync(await flow.ParentEntryAsync(), flow.Step());

        var afterFirst = (await flow.StagedAsync()).ToDictionary(r => r.ContentId);
        afterFirst.Should().HaveCount(3);
        afterFirst[flaky.Id].Actions[0].Status.Should().Be(AttemptStatus.Pending, "it failed once and waits for its retry");
        afterFirst[flaky.Id].Actions[0].Attempts.Should().Be(1);
        foreach (var student in steady)
        {
            afterFirst[student.Id].Status.Should().Be(RunStatus.Succeeded, "one entry failing does not fail the others");
            afterFirst[student.Id].Actions[0].Attempts.Should().Be(1);
        }

        await flow.Harness.WithHostedRunnerPausedAsync(async () =>
        {
            await flow.Harness.MakeDueAsync(afterFirst[flaky.Id].Id);
            await flow.Harness.DrainAsync(afterFirst[flaky.Id].Id);
        });

        var afterRetry = (await flow.StagedAsync()).ToDictionary(r => r.ContentId);
        afterRetry[flaky.Id].Status.Should().Be(RunStatus.Succeeded);
        afterRetry[flaky.Id].Actions[0].Attempts.Should().Be(2);
        foreach (var student in steady)
        {
            afterRetry[student.Id].Actions[0].Attempts.Should().Be(1, "the retry of one entry does not run the others again");
        }
    }

    /// <summary>
    /// What this shows is the query's reads: another tenant's students are not found by a query run in
    /// this one. It does not reach the step's own tenant check, which only a session of another
    /// tenant than the run's would: see <see cref="A_session_of_another_tenant_than_the_runs_stages_nothing"/>.
    /// </summary>
    [Fact]
    public async Task Another_tenants_entries_are_never_staged()
    {
        var flow = new ForEachFlow(factory);
        var mine = new[] { flow.Student("mine one"), flow.Student("mine two") };
        var theirs = new[] { flow.Student("theirs one"), flow.Student("theirs two"), flow.Student("theirs three") };
        var other = QueryKit.Tenant();
        await flow.SeedStudentsAsync(null, mine);
        await flow.SeedStudentsAsync(other, theirs);
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync();

        var run = await flow.RunParentAsync(await flow.ParentEntryAsync(), flow.Step());

        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        var staged = await flow.StagedAsync();
        staged.Should().HaveCount(2);
        staged.Select(r => r.ContentId).Should().BeEquivalentTo(mine.Select(s => s.Id));
        (await flow.StagedAsync(other)).Should().BeEmpty("the runs are staged in the parent run's tenant and nowhere else");
    }

    [Fact]
    public async Task An_entry_that_does_not_meet_the_targets_conditions_is_skipped_and_counted()
    {
        var flow = new ForEachFlow(factory);
        await flow.SeedStudentsAsync(null, flow.Student("Ada"), flow.Student("Bo"));
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync(w => w.Conditions = new() { ["Name"] = "Ada" });

        var run = await flow.RunParentAsync(await flow.ParentEntryAsync(), flow.Step());

        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        (await flow.StagedAsync()).Should().ContainSingle();
        run.Actions[0].Outputs.Should().Contain("matched", "2").And.Contain("staged", "1").And.Contain("skipped", "1");
    }

    [Fact]
    public async Task A_target_that_is_switched_off_or_has_its_own_for_each_fails_the_step_and_stages_nothing()
    {
        var (flow, parent, _) = await SeededAsync(2);
        var off = await SecondTargetAsync(flow, w => w.Enabled = false);
        var nesting = await SecondTargetAsync(flow, w =>
            w.Actions = [new WorkflowAction { Type = "ForEach", Parameters = new() { ["Query"] = flow.QuerySlug, ["Workflow"] = "x" } }]);

        var offRun = await flow.RunParentAsync(parent, flow.Step(workflow: off.Name));
        var nestedRun = await flow.RunParentAsync(parent, flow.Step(workflow: nesting.Name));

        offRun.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        offRun.Actions[0].Error.Should().Contain("switched off");
        nestedRun.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        nestedRun.Actions[0].Error.Should().Contain("has a ForEach step");
        (await flow.Harness.RunsOfAsync(off.Id)).Should().BeEmpty();
        (await flow.Harness.RunsOfAsync(nesting.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_target_in_another_tenant_is_not_found_and_stages_nothing()
    {
        var (flow, parent, _) = await SeededAsync(2);
        var elsewhere = "fe-elsewhere-" + Guid.NewGuid().ToString("n")[..8];
        await using (var session = flow.Store.LightweightSession(QueryKit.Tenant()))
        {
            session.Store(new WorkflowDefinition
            {
                Id = Guid.NewGuid(), Name = elsewhere, TriggerContentType = flow.Students, TriggerContentTypes = [flow.Students],
                TriggerEvent = WorkflowEvents.Updated, TriggerEvents = [WorkflowEvents.Updated],
                Actions = [new WorkflowAction { Type = WorkflowStopHarness.Counting }],
            });
            await session.SaveChangesAsync(Ct);
        }

        var run = await flow.RunParentAsync(parent, flow.Step(workflow: elsewhere));

        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Error.Should().Contain("No workflow named").And.Contain("in this tenant");
    }

    [Fact]
    public async Task A_query_that_finds_nothing_succeeds_with_nothing_staged()
    {
        var flow = new ForEachFlow(factory);
        await flow.SeedStudentsAsync(null);
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync();

        var run = await flow.RunParentAsync(await flow.ParentEntryAsync(), flow.Step());

        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        run.Actions[0].Outputs.Should().Contain("matched", "0").And.Contain("staged", "0");
    }

    [Fact]
    public async Task A_cap_of_1000_stages_a_thousand_entries()
    {
        var (flow, parent, _) = await SeededAsync(1000);

        var run = await flow.RunParentAsync(parent, flow.Step(cap: "1000"));

        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        run.Actions[0].Outputs.Should().Contain("matched", "1000").And.Contain("staged", "1000");
        (await flow.StagedAsync()).Should().HaveCount(1000);
    }

    [Fact]
    public async Task A_cap_of_1000_refuses_a_thousand_and_one_and_stages_nothing()
    {
        var (flow, parent, _) = await SeededAsync(1001);

        var run = await flow.RunParentAsync(parent, flow.Step(cap: "1000"));

        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Error.Should().Contain("more than the cap of 1000");
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_target_that_does_not_run_on_the_type_the_query_finds_fails_the_step_at_run_time()
    {
        var flow = new ForEachFlow(factory);
        await flow.SeedStudentsAsync(null, flow.Student("One"));
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync(w =>
        {
            w.TriggerContentType = "some-other-type";
            w.TriggerContentTypes = ["some-other-type"];
        });

        var run = await flow.RunParentAsync(await flow.ParentEntryAsync(), flow.Step());

        run.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        run.Actions[0].Error.Should().Contain("does not run on entries of type");
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_in_a_named_tenant_stages_its_runs_in_that_tenant_and_nowhere_else()
    {
        var tenant = QueryKit.Tenant();
        var flow = new ForEachFlow(factory) { Tenant = tenant };
        var students = new[] { flow.Student("One"), flow.Student("Two") };
        await flow.SeedStudentsAsync(tenant, students);
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync();

        var run = await flow.RunParentAsync(await flow.ParentEntryAsync(), flow.Step());

        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        run.Actions[0].Outputs.Should().Contain("staged", "2");
        (await flow.StagedAsync()).Select(r => r.ContentId).Should().BeEquivalentTo(students.Select(s => s.Id));
        (await flow.StagedInDefaultTenantAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_session_of_another_tenant_than_the_runs_stages_nothing()
    {
        var (flow, parent, _) = await SeededAsync(2);
        using var scope = factory.Services.CreateScope();
        var (action, context) = await DirectAsync(scope, flow, parent, tenantId: "not-the-sessions-tenant");

        var result = await action.RunAsync(context, Ct);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain("not given the tenant of its run");
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_gone_since_the_query_ran_is_skipped_and_counted()
    {
        var (flow, parent, students) = await SeededAsync(2);
        using var scope = factory.Services.CreateScope();
        var gone = Guid.NewGuid();
        var (action, context) = await DirectAsync(scope, flow, parent, rows: new FixedRows([students[0].Id, gone, students[1].Id]));

        var result = await action.RunAsync(context, Ct);

        result.Succeeded.Should().BeTrue(result.Error);
        result.Outputs.Should().Contain("matched", "3").And.Contain("staged", "2").And.Contain("skipped", "1");
        (await flow.StagedAsync()).Select(r => r.ContentId).Should().BeEquivalentTo(students.Select(s => s.Id));
    }

    [Fact]
    public async Task An_undo_of_the_step_stages_nothing()
    {
        var (flow, parent, _) = await SeededAsync(2);
        using var scope = factory.Services.CreateScope();
        var (action, context) = await DirectAsync(scope, flow, parent, undoing: true);

        var result = await action.RunAsync(context, Ct);

        result.Succeeded.Should().BeTrue(result.Error);
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// A delete of the target holds the workflow's definition lock until it commits. The step takes
    /// the same lock before it reads the target, so it waits, then finds the workflow gone and stages
    /// nothing. Without the lock it reads the target a moment before the delete commits and saves its
    /// runs after it.
    /// </summary>
    /// <remarks>
    /// The delete is this test's own session, holding the lock with the workflow deleted and not yet
    /// saved. The test waits for the step to appear as a waiter on that lock in pg_locks, then lets
    /// the delete commit.
    /// </remarks>
    [Fact]
    public async Task A_delete_holding_the_targets_lock_makes_the_step_find_no_target_and_stage_nothing()
    {
        var (flow, parent, _) = await SeededAsync(2);
        using var scope = factory.Services.CreateScope();
        var (action, context) = await DirectAsync(scope, flow, parent);

        Task<WorkflowActionResult> step;
        await using (var deleting = flow.Store.LightweightSession())
        {
            await WorkflowDefinitionLock.TakeAsync(deleting, flow.TargetId, Ct);
            deleting.Delete<WorkflowDefinition>(flow.TargetId);

            step = Task.Run(() => action.RunAsync(context, Ct), Ct);

            (await WaitsOnTheLockAsync(WorkflowDefinitionLock.Key(deleting.TenantId, flow.TargetId))).Should().BeTrue(
                "the step has to be queued behind the delete on the target's lock, or the race the test sets up never formed");
            step.IsCompleted.Should().BeFalse();

            await deleting.SaveChangesAsync(Ct);
        }

        var result = await step;

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain("No workflow named");
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Each_time_the_step_runs_it_writes_one_audit_row_with_counts_and_no_entry_id()
    {
        var (flow, parent, students) = await SeededAsync(3);

        var first = await flow.RunParentAsync(parent, flow.Step());
        var afterFirst = await flow.Harness.AuditOfAsync("workflow.fan-out", flow.TargetId);
        await flow.RunStepAgainAsync(first);
        var afterSecond = await flow.Harness.AuditOfAsync("workflow.fan-out", flow.TargetId);

        afterFirst.Should().ContainSingle();
        afterSecond.Should().HaveCount(2, "a repeat of the step is a run of the step, and says what it found");
        var row = JsonSerializer.Serialize(afterFirst[0].Metadata);
        row.Should().Contain(flow.TargetName).And.Contain(first.Id.ToString()).And.Contain("\"staged\":3").And.Contain("\"existing\":0");
        foreach (var student in students) row.Should().NotContain(student.Id.ToString());
        afterFirst[0].TargetType.Should().Be(nameof(WorkflowDefinition));
    }

    /// <summary>
    /// The pair is sound when saved. Then the parent's trigger is changed by a write that no save
    /// check sees, to the type the target writes, and the step refuses to start the target.
    /// </summary>
    [Fact]
    public async Task A_parent_whose_trigger_was_changed_to_the_type_its_target_writes_fails_the_step_and_stages_nothing()
    {
        var flow = new ForEachFlow(factory);
        await flow.SeedStudentsAsync(null, flow.Student("One"));
        await flow.SaveQueryAsync();
        await flow.StoreTargetAsync(w => w.Actions =
            [new WorkflowAction { Type = "CreateEntry", Parameters = new() { ["ContentType"] = flow.Students } }]);
        var parentEntry = await flow.ParentEntryAsync();
        var parent = new WorkflowDefinition
        {
            Id = Guid.NewGuid(), Name = "fe-loop-parent-" + Guid.NewGuid().ToString("n")[..6], TriggerContentType = "enrollment",
            TriggerContentTypes = ["enrollment"], TriggerEvent = WorkflowEvents.Created, TriggerEvents = [WorkflowEvents.Created],
            Actions = [new WorkflowAction { Type = "ForEach", Parameters = new() { ["Query"] = flow.QuerySlug, ["Workflow"] = flow.TargetName } }],
        };
        await using (var session = flow.Store.LightweightSession())
        {
            session.Store(parent);
            await session.SaveChangesAsync(Ct);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var validated = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(parent, Ct);
            validated.Errors.Should().BeEmpty("the pair is sound as saved");
        }

        parent.TriggerContentType = flow.Students;
        parent.TriggerContentTypes = [flow.Students];
        await using (var session = flow.Store.LightweightSession())
        {
            session.Update(parent);
            await session.SaveChangesAsync(Ct);
        }

        using var run = factory.Services.CreateScope();
        var (action, context) = await DirectAsync(run, flow, parentEntry, parentWorkflow: parent.Id);

        var result = await action.RunAsync(context, Ct);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse("the same answer on every retry");
        result.Error.Should().Contain("could start the next one");
        (await flow.StagedAsync()).Should().BeEmpty();
    }

    private async Task<(ForEachAction Action, WorkflowContext Context)> DirectAsync(
        IServiceScope scope, ForEachFlow flow, Guid parentEntry, string? tenantId = null, IContextQueryRunner? rows = null, bool undoing = false,
        Guid? parentWorkflow = null)
    {
        var sp = scope.ServiceProvider;
        var session = sp.GetRequiredService<IDocumentSession>();
        var parent = (await session.LoadAsync<Content>(parentEntry, Ct))!;

        var action = new ForEachAction(
            session, rows ?? sp.GetRequiredService<IContextQueryRunner>(), sp.GetRequiredService<ITemplateVariableExtractor>(),
            sp.GetRequiredService<IWorkflowRunQueue>(), sp.GetRequiredService<ILogger<ForEachAction>>());
        var context = new WorkflowContext
        {
            Parameters = new()
            {
                ["Query"] = flow.QuerySlug, ["Workflow"] = flow.TargetName,
                ["RunId"] = Guid.NewGuid().ToString(), ["WorkflowId"] = (parentWorkflow ?? Guid.NewGuid()).ToString(),
            },
            Content = parent,
            TriggerEvent = WorkflowEvents.Created,
            EventSequence = 0,
            TenantId = tenantId ?? TenantScopes.SlugFor(session.TenantId),
            Undoing = undoing,
        };
        return (action, context);
    }

    /// <summary>Whether some session waits on the advisory lock with this key, within ten seconds.</summary>
    private async Task<bool> WaitsOnTheLockAsync(string key)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(factory.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                select count(*) from pg_locks
                where locktype = 'advisory' and not granted
                  and ((classid::bigint << 32) | objid::bigint) = hashtextextended(@key, 0)
                """, connection);
            command.Parameters.AddWithValue("key", key);
            if ((long)(await command.ExecuteScalarAsync(Ct))! > 0) return true;

            await Task.Delay(25, Ct);
        }

        return false;
    }

    /// <summary>A query runner that finds the ids it was given, whatever the query says.</summary>
    private sealed class FixedRows(IReadOnlyList<Guid> ids) : IContextQueryRunner
    {
        public Task<QueryResult> RunAsync(QueryDefinition definition, QueryRunContext context, CancellationToken ct) =>
            Task.FromResult(new QueryResult([.. ids.Select(_ => new Dictionary<string, object>())], null) { Ids = ids });

        public Task<string?> ValidateAsync(QueryDefinition definition, QueryRunContext context, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    private static async Task<(string Name, Guid Id)> SecondTargetAsync(ForEachFlow flow, Action<WorkflowDefinition> shape)
    {
        var name = "fe-second-" + Guid.NewGuid().ToString("n")[..8];
        var id = await flow.Harness.StoreWorkflowAsync(w =>
        {
            w.Name = name;
            w.TriggerContentType = flow.Students;
            w.TriggerContentTypes = [flow.Students];
            w.TriggerEvent = WorkflowEvents.Updated;
            w.TriggerEvents = [WorkflowEvents.Updated];
            shape(w);
        });
        return (name, id);
    }
}
