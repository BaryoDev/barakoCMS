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

    /// <summary>How the student type marks its Name field. A parent that reads as a visitor sees Public fields only.</summary>
    public SensitivityLevel NameLevel { get; init; } = SensitivityLevel.Public;

    /// <summary>The tenant the query, the target, the parent and its run are stored in. Null is the default tenant.</summary>
    public string? Tenant { get; init; }

    private IDocumentSession Open() => Tenant is null ? Store.LightweightSession() : Store.LightweightSession(Tenant);

    /// <summary>The student type, with the entries, in a tenant (the default one when none is named).</summary>
    public Task SeedStudentsAsync(string? tenant, params Content[] students) =>
        SeedAsync(Store, tenant, Type(Students, Field("Name", level: NameLevel), Field("Fails")), students, Ct);

    public Content Student(string name, int fails = 0) =>
        Entry(Students, new() { ["Name"] = name, ["Fails"] = fails.ToString() });

    public async Task SaveQueryAsync(Action<QueryDefinition>? shape = null)
    {
        var definition = new QueryDefinition
        {
            Id = Guid.NewGuid(), Name = "Every student", Slug = QuerySlug, ContentType = Students, Fields = ["Name"], Limit = 5,
        };
        shape?.Invoke(definition);

        await using var session = Open();

        // A second save under the same slug replaces the first: the slug is unique.
        var existing = await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == QuerySlug, Ct);
        if (existing is not null) definition.Id = existing.Id;

        session.Store(definition);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>The workflow each entry is run through: it starts for a student, and its one step fails as many times as the entry says.</summary>
    public async Task StoreTargetAsync(Action<WorkflowDefinition>? shape = null)
    {
        var workflow = new WorkflowDefinition
        {
            Id = Guid.NewGuid(),
            Name = TargetName,
            TriggerContentType = Students,
            TriggerContentTypes = [Students],
            TriggerEvent = WorkflowEvents.Updated,
            TriggerEvents = [WorkflowEvents.Updated],
            Actions = [new WorkflowAction
            {
                Type = AttemptHistoryRunnerAction.ActionType,
                Parameters = new() { ["FailTimes"] = "{{data.Fails}}" },
            }],
        };
        shape?.Invoke(workflow);

        await using var session = Open();
        session.Store(workflow);
        await session.SaveChangesAsync(Ct);
        TargetId = workflow.Id;
    }

    /// <summary>A user who reads the students, and an entry they made: the entry the parent run is for.</summary>
    public async Task<Guid> ParentEntryAsync()
    {
        var actor = await QueryKit.ActorAsync(Store, Ct, (Students, null));
        var parent = Entry("fe-parent", new() { ["Name"] = "parent" }, createdBy: actor);

        await using var session = Open();
        session.Store(parent);

        if (Tenant is not null)
        {
            // The actor and their role are the account's. Their membership is what makes them a
            // member of this tenant, as a person who works in it is.
            await using var global = Store.QuerySession();
            var user = await global.LoadAsync<User>(actor, Ct);
            session.Store(new Membership
            {
                Id = Guid.NewGuid(), UserId = actor, TenantSlug = Tenant, Status = MembershipStatus.Active, RoleIds = [.. user!.RoleIds],
            });
        }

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
        var parentWorkflow = await StoreParentWorkflowAsync();
        WorkflowRun run = null!;

        await Harness.WithHostedRunnerPausedAsync(async () =>
        {
            var seeded = await Harness.SeedRunAsync(parentWorkflow, parentEntry, attempts, shape: r =>
            {
                r.TriggerEvent = WorkflowEvents.Created;
                r.TriggeringEventSequence = 0;
            }, tenant: Tenant);
            await DrainAsync(seeded.Id);
            run = await LoadRunAsync(seeded.Id);

            if (drainStaged)
            {
                await DrainAsync([.. (await StagedAsync()).Select(r => r.Id)]);
            }
        });

        return run;
    }

    private async Task<Guid> StoreParentWorkflowAsync()
    {
        if (Tenant is null) return await Harness.StoreWorkflowAsync();

        var parent = new WorkflowDefinition
        {
            Id = Guid.NewGuid(), Name = WorkflowStopHarness.NewName("fe-parent"), TriggerContentType = Students,
            TriggerContentTypes = [Students], TriggerEvent = WorkflowEvents.Published, TriggerEvents = [WorkflowEvents.Published],
            Actions = [new WorkflowAction { Type = WorkflowStopHarness.Counting }],
        };
        await using var session = Open();
        session.Store(parent);
        await session.SaveChangesAsync(Ct);
        return parent.Id;
    }

    /// <summary>
    /// Drains the runs. A run in a named tenant is not one the harness can see, so the runner is
    /// offered work until none of the named runs is waiting, or nothing is due.
    /// </summary>
    private async Task DrainAsync(params Guid[] runIds)
    {
        if (Tenant is null)
        {
            await Harness.DrainAsync(runIds);
            return;
        }

        var runner = Harness.NewRunner();
        for (var pass = 0; pass < 500 && await runner.RunOnceAsync(Ct); pass++)
        {
            await using var session = Store.QuerySession(Tenant);
            if (!await session.Query<WorkflowRun>().Where(r => r.Id.IsOneOf(runIds)
                    && (r.Status == RunStatus.Pending || r.Status == RunStatus.Running)).AnyAsync(Ct))
            {
                return;
            }
        }
    }

    public async Task<WorkflowRun> LoadRunAsync(Guid id)
    {
        await using var session = Tenant is null ? Store.QuerySession() : Store.QuerySession(Tenant);
        var run = await session.LoadAsync<WorkflowRun>(id, Ct);
        run.Should().NotBeNull();
        return run!;
    }

    /// <summary>Sets a finished step back to pending, as a retry of it or a takeover after its node stopped would, and runs it again.</summary>
    public async Task<WorkflowRun> RunStepAgainAsync(WorkflowRun parent)
    {
        await Harness.WithHostedRunnerPausedAsync(async () =>
        {
            await using (var session = Open())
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

            await DrainAsync(parent.Id);
        });

        return await LoadRunAsync(parent.Id);
    }

    /// <summary>The runs of the target in the default tenant, whatever tenant the flow works in.</summary>
    public async Task<List<WorkflowRun>> StagedInDefaultTenantAsync()
    {
        await using var session = Store.QuerySession();
        return [.. await session.Query<WorkflowRun>().Where(r => r.WorkflowDefinitionId == TargetId).ToListAsync(Ct)];
    }

    /// <summary>The runs of the target, in the given tenant or else the flow's own.</summary>
    public async Task<List<WorkflowRun>> StagedAsync(string? tenant = null)
    {
        tenant ??= Tenant;
        await using var session = tenant is null ? Store.QuerySession() : Store.QuerySession(tenant);
        var staged = await session.Query<WorkflowRun>().Where(r => r.WorkflowDefinitionId == TargetId).ToListAsync(Ct);
        return [.. staged];
    }
}
