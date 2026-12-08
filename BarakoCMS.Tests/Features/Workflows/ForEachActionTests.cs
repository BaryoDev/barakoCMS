using BarakoCMS.Tests.Features.Connectors;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Models;
using FluentAssertions;
using Marten;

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
        run.Actions[0].Error.Should().Contain("3 staged").And.NotContain(students[0].Id.ToString());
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
        run.Actions[0].Error.Should().Contain("more than the cap of 2").And.Contain("no run was staged");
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
