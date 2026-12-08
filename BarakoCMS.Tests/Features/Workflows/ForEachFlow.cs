using BarakoCMS.Tests.Features.Connectors;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Connectors.QueryKit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// What the ForEach tests share: a student type with a saved query that finds every student, a
/// target workflow that starts for a student, and a parent run whose one step is the ForEach.
/// </summary>
/// <remarks>
/// The parent runs with the hosted runner stopped, so what a run looks like after a drain is not a
/// race. The target's step is a test action that fails a number of times that each entry's own
/// <c>Fails</c> field names, which is how one entry is made to fail and the others not.
/// </remarks>
internal sealed class ForEachFlow(IntegrationTestFixture factory)
{
    public WorkflowStopHarness Harness { get; } = new(factory);

    public IDocumentStore Store => Harness.Store;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public string Students { get; } = TypeName();

    public string QuerySlug { get; } = "fe-" + Guid.NewGuid().ToString("n")[..10];

    public string TargetName { get; } = "fe-target-" + Guid.NewGuid().ToString("n")[..10];

    public Guid TargetId { get; private set; }

    /// <summary>The student type, with the entries, in a tenant (the default one when none is named).</summary>
    public Task SeedStudentsAsync(string? tenant, params Content[] students) =>
        SeedAsync(Store, tenant, Type(Students, Field("Name"), Field("Fails")), students, Ct);

    public Content Student(string name, int fails = 0) =>
        Entry(Students, new() { ["Name"] = name, ["Fails"] = fails.ToString() });

    public async Task SaveQueryAsync(Action<QueryDefinition>? shape = null)
    {
        var definition = new QueryDefinition
        {
            Id = Guid.NewGuid(), Name = "Every student", Slug = QuerySlug, ContentType = Students, Fields = ["Name"], Limit = 5,
        };
        shape?.Invoke(definition);

        await using var session = Store.LightweightSession();

        // A second save under the same slug replaces the first: the slug is unique.
        var existing = await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == QuerySlug, Ct);
        if (existing is not null) definition.Id = existing.Id;

        session.Store(definition);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>The workflow each entry is run through: it starts for a student, and its one step fails as many times as the entry says.</summary>
    public async Task StoreTargetAsync(Action<WorkflowDefinition>? shape = null)
    {
        TargetId = await Harness.StoreWorkflowAsync(w =>
        {
            w.Name = TargetName;
            w.TriggerContentType = Students;
            w.TriggerContentTypes = [Students];
            w.TriggerEvent = WorkflowEvents.Updated;
            w.TriggerEvents = [WorkflowEvents.Updated];
            w.Actions = [new WorkflowAction
            {
                Type = AttemptHistoryRunnerAction.ActionType,
                Parameters = new() { ["FailTimes"] = "{{data.Fails}}" },
            }];
            shape?.Invoke(w);
        });
    }

    /// <summary>A user who reads the students, and an entry they made: the entry the parent run is for.</summary>
    public async Task<Guid> ParentEntryAsync()
    {
        var actor = await QueryKit.ActorAsync(Store, Ct, (Students, null));
        var parent = Entry("fe-parent", new() { ["Name"] = "parent" }, createdBy: actor);

        await using var session = Store.LightweightSession();
        session.Store(parent);
        await session.SaveChangesAsync(Ct);
        return parent.Id;
    }

    public WorkflowActionAttempt Step(string? cap = null, string? workflow = null, string? query = null)
    {
        var attempt = WorkflowStopHarness.Waiting(ForEachTargets.Type, due: true);
        attempt.Parameters = new()
        {
            ["Query"] = query ?? QuerySlug,
            ["Workflow"] = workflow ?? TargetName,
        };
        if (cap is not null) attempt.Parameters["Cap"] = cap;
        attempt.Capture = ["matched", "staged", "existing", "skipped"];
        return attempt;
    }

    /// <summary>Runs the parent once and drains it. The runs it staged are left for the hosted runner: see <see cref="RunParentAndStagedAsync"/>.</summary>
    public Task<WorkflowRun> RunParentAsync(Guid parentEntry, params WorkflowActionAttempt[] attempts) =>
        RunParentAsync(parentEntry, attempts, drainStaged: false);

    /// <summary>Runs the parent and then every run it staged, with the hosted runner stopped throughout.</summary>
    public Task<WorkflowRun> RunParentAndStagedAsync(Guid parentEntry, params WorkflowActionAttempt[] attempts) =>
        RunParentAsync(parentEntry, attempts, drainStaged: true);

    private async Task<WorkflowRun> RunParentAsync(Guid parentEntry, WorkflowActionAttempt[] attempts, bool drainStaged)
    {
        var parentWorkflow = await Harness.StoreWorkflowAsync();
        WorkflowRun run = null!;

        await Harness.WithHostedRunnerPausedAsync(async () =>
        {
            var seeded = await Harness.SeedRunAsync(parentWorkflow, parentEntry, attempts, shape: r =>
            {
                r.TriggerEvent = WorkflowEvents.Created;
                r.TriggeringEventSequence = 0;
            });
            await Harness.DrainAsync();
            run = await Harness.LoadRunAsync(seeded.Id);

            if (drainStaged)
            {
                await Harness.DrainAsync([.. (await StagedAsync()).Select(r => r.Id)]);
            }
        });

        return run;
    }

    /// <summary>Sets a finished step back to pending, as a retry of it or a takeover after its node stopped would, and runs it again.</summary>
    public async Task<WorkflowRun> RunStepAgainAsync(WorkflowRun parent)
    {
        await Harness.WithHostedRunnerPausedAsync(async () =>
        {
            await using (var session = Store.LightweightSession())
            {
                var read = await session.LoadAsync<WorkflowRun>(parent.Id, Ct);
                var step = read!.Actions[0];
                step.Status = AttemptStatus.Pending;
                step.NextAttemptAt = null;
                step.CompletedAt = null;
                read.CompletedAt = null;
                read.Recompute();
                session.Update(read);
                await session.SaveChangesAsync(Ct);
            }

            await Harness.DrainAsync(parent.Id);
        });

        return await Harness.LoadRunAsync(parent.Id);
    }

    public async Task<List<WorkflowRun>> StagedAsync(string? tenant = null)
    {
        await using var session = tenant is null ? Store.QuerySession() : Store.QuerySession(tenant);
        var staged = await session.Query<WorkflowRun>().Where(r => r.WorkflowDefinitionId == TargetId).ToListAsync(Ct);
        return [.. staged];
    }
}
