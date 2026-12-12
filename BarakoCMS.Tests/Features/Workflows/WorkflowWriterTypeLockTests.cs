using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Events;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Decisions;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// The workflow steps that write an entry take the type's lock, shared, before they read the entry or
/// the type, as an entry update does, so a field change that finishes while a step waits is never
/// overwritten by a copy read before it.
/// </summary>
/// <remarks>
/// Each test holds the exclusive lock from a second session, as a field change that is starting does,
/// starts the step, waits until pg_locks shows it queued on that key, then commits what the change
/// leaves and releases the lock. The step cannot have read before the change, so what it stores
/// proves it read afterwards. The one wait is a bounded poll of pg_locks.
/// </remarks>
[Collection("Integration2")]
public class WorkflowWriterTypeLockTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TimeSpan Limit => TypeLockProbe.Limit;

    private IDocumentStore Store => fixture.Services.GetRequiredService<IDocumentStore>();

    private static string Tag() => Guid.NewGuid().ToString("n")[..10];

    private static IConfiguration Plain => new ConfigurationBuilder().Build();

    private static IConfiguration RequiringDefinedTypes => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Content:RequireContentType"] = "true" })
        .Build();

    private static ContentWriter WriterOver(IDocumentSession session) =>
        new(session, new ContentSourcingPolicyService(session), Plain);

    private async Task<Guid> SeedAsync(string type, Dictionary<string, object> data)
    {
        var id = Guid.NewGuid();
        await using var seed = Store.LightweightSession();
        await WriterOver(seed).CreateAsync(
            new ContentCreated(id, type, data, ContentStatus.Published, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow), Ct);
        await seed.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<Content> StoredAsync(Guid id)
    {
        await using var read = Store.QuerySession();
        return (await read.LoadAsync<Content>(id, Ct))!;
    }

    /// <summary>What a rename of Title to Heading leaves in an entry, appended in the session that holds the lock.</summary>
    private static async Task RenameTitleAsync(IDocumentSession holder, Guid id)
    {
        var entry = (await holder.LoadAsync<Content>(id, Ct))!;
        var data = new Dictionary<string, object>(entry.Data);
        data["Heading"] = data["Title"];
        data.Remove("Title");
        await WriterOver(holder).AppendAsync(entry, new ContentUpdated(id, data, Guid.NewGuid(), entry.SearchText, DateTime.UtcNow), Ct);
    }

    private async Task<(WorkflowActionResult Result, Content Stored)> RunUpdateFieldBehindARenameAsync(string field, string value)
    {
        var type = "wfupd" + Tag();
        var id = await SeedAsync(type, new Dictionary<string, object> { ["Title"] = "old", ["Priority"] = "Low" });

        Task<WorkflowActionResult> run;
        await using (var holder = Store.LightweightSession())
        {
            await FieldChanges.LockTypeAsync(holder, type, Ct);

            run = Task.Run(async () =>
            {
                await using var session = Store.LightweightSession();
                var action = new UpdateFieldAction(
                    session, WriterOver(session), new ContentLifecycleRunner([], session), NullLogger<UpdateFieldAction>.Instance);
                return await action.RunAsync(
                    new Dictionary<string, string> { ["Field"] = field, ["Value"] = value },
                    new Content { Id = id, ContentType = type, LastModifiedBy = Guid.NewGuid() }, Ct);
            }, Ct);
            (await TypeLockProbe.QueuedBeforeAsync(Store, holder.TenantId, type, run, Ct))
                .Should().BeTrue("the step is queued behind the exclusive lock, not past it");

            await RenameTitleAsync(holder, id);
            await holder.SaveChangesAsync(Ct);
        }

        return (await run.WaitAsync(Limit, Ct), await StoredAsync(id));
    }

    [Fact]
    public async Task An_UpdateField_step_waits_for_a_field_change_starting_on_its_type_and_keeps_what_the_change_left()
    {
        var (result, stored) = await RunUpdateFieldBehindARenameAsync("data.Priority", "High");

        result.Succeeded.Should().BeTrue(result.Error);
        stored.Data.Should().NotContainKey("Title", "the step wrote from the entry as the rename left it, not from the copy before");
        stored.Data["Heading"].ToString().Should().Be("old");
        stored.Data["Priority"].ToString().Should().Be("High");
    }

    [Fact]
    public async Task An_UpdateField_status_step_waits_for_the_lock_too()
    {
        var (result, stored) = await RunUpdateFieldBehindARenameAsync("Status", "Draft");

        result.Succeeded.Should().BeTrue(result.Error);
        stored.Status.Should().Be(ContentStatus.Draft);
        stored.Data.Should().ContainKey("Heading").And.NotContainKey("Title");
    }

    [Fact]
    public async Task A_CreateTask_step_reads_its_type_after_a_definition_committed_while_it_waited()
    {
        var type = "wftask" + Tag();

        Task<WorkflowActionResult> run;
        await using (var holder = Store.LightweightSession())
        {
            await FieldChanges.LockTypeAsync(holder, type, Ct);

            run = Task.Run(async () =>
            {
                await using var session = Store.LightweightSession();
                var action = new CreateTaskAction(session, NullLogger<CreateTaskAction>.Instance, WriterOver(session), RequiringDefinedTypes);
                return await action.RunAsync(
                    new Dictionary<string, string> { ["ContentType"] = type, ["Title"] = "Follow up" },
                    new Content { Id = Guid.NewGuid(), ContentType = "trigger", LastModifiedBy = Guid.NewGuid() }, Ct);
            }, Ct);
            (await TypeLockProbe.QueuedBeforeAsync(Store, holder.TenantId, type, run, Ct))
                .Should().BeTrue("the step is queued behind the exclusive lock, not past it");

            // The type does not exist until the change commits, and the deployment refuses an undefined type.
            holder.Store(new ContentTypeDefinition
            {
                Id = Guid.NewGuid(), Name = type, DisplayName = type,
                Fields = [new FieldDefinition { Name = "Title", Type = "string" }],
            });
            await holder.SaveChangesAsync(Ct);
        }

        var result = await run.WaitAsync(Limit, Ct);

        result.Succeeded.Should().BeTrue(result.Error);
        await using var read = Store.QuerySession();
        (await read.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct)).Should().HaveCount(1);
    }

    [Fact]
    public async Task A_Decision_step_reads_its_task_type_after_a_definition_committed_while_it_waited()
    {
        var type = "wfdec" + Tag();
        var roleId = Guid.NewGuid();
        var roleName = "Approvers-" + roleId.ToString("n")[..12];
        await using (var seed = Store.LightweightSession())
        {
            seed.Store(new Role { Id = roleId, Name = roleName, TenantSlug = Tenant.DefaultSlug });
            await seed.SaveChangesAsync(Ct);
        }

        try
        {
            var key = $"{Guid.NewGuid():N}-0";
            var taskId = DeterministicId.From(key);

            Task<WorkflowActionResult> run;
            await using (var holder = Store.LightweightSession())
            {
                await FieldChanges.LockTypeAsync(holder, type, Ct);

                run = Task.Run(async () =>
                {
                    using var scope = fixture.Services.CreateScope();
                    var services = scope.ServiceProvider;
                    var session = services.GetRequiredService<IDocumentSession>();
                    var action = new DecisionAction(
                        session, WriterOver(session), services, NullLogger<DecisionAction>.Instance, RequiringDefinedTypes);
                    return await action.RunAsync(new WorkflowContext
                    {
                        Parameters = new Dictionary<string, string>
                        {
                            ["Title"] = "Approve", ["Options"] = JsonSerializer.Serialize(new[] { new { id = "yes", label = "Yes" }, new { id = "no", label = "No" } }),
                            ["Timeout"] = "2h", ["AssigneeRole"] = roleName, ["TaskType"] = type,
                            ["IdempotencyKey"] = key, ["RunId"] = Guid.NewGuid().ToString(),
                        },
                        Content = new Content { Id = Guid.NewGuid(), ContentType = "article" },
                        TriggerEvent = WorkflowEvents.Published,
                    }, Ct);
                }, Ct);
                (await TypeLockProbe.QueuedBeforeAsync(Store, holder.TenantId, type, run, Ct))
                    .Should().BeTrue("the step is queued behind the exclusive lock, not past it");

                holder.Store(new ContentTypeDefinition
                {
                    Id = Guid.NewGuid(), Name = type, DisplayName = type,
                    Fields = [new FieldDefinition { Name = "Title", Type = "string" }],
                });
                await holder.SaveChangesAsync(Ct);
            }

            var result = await run.WaitAsync(Limit, Ct);

            result.Parked.Should().BeTrue(result.Error);
            (await StoredAsync(taskId)).ContentType.Should().Be(type);
        }
        finally
        {
            await using var cleanup = Store.LightweightSession();
            cleanup.HardDelete<Role>(roleId);
            await cleanup.SaveChangesAsync(Ct);
        }
    }

    [Fact]
    public async Task Marking_a_decision_task_waits_for_a_field_change_starting_on_its_type_and_keeps_what_the_change_left()
    {
        var type = "wfmark" + Tag();
        var id = await SeedAsync(type, new Dictionary<string, object>
        {
            ["Title"] = "Approve", [DecisionTasks.StateField] = DecisionTasks.Open,
        });
        var task = await StoredAsync(id);
        var answeredBy = Guid.NewGuid();

        Task<bool> run;
        await using (var holder = Store.LightweightSession())
        {
            await FieldChanges.LockTypeAsync(holder, type, Ct);

            // The caller loaded the task before the change started, and marks it from that copy.
            run = Task.Run(async () =>
            {
                await using var session = Store.LightweightSession();
                return await DecisionTasks.MarkAsync(
                    WriterOver(session), session, NullLogger.Instance, task, DecisionTasks.Answered, answeredBy, "yes", null, Ct);
            }, Ct);
            (await TypeLockProbe.QueuedBeforeAsync(Store, holder.TenantId, type, run, Ct))
                .Should().BeTrue("the write is queued behind the exclusive lock, not past it");

            await RenameTitleAsync(holder, id);
            await holder.SaveChangesAsync(Ct);
        }

        (await run.WaitAsync(Limit, Ct)).Should().BeTrue();
        var stored = await StoredAsync(id);
        stored.Data.Should().NotContainKey("Title", "the mark was made from the task as the rename left it");
        stored.Data["Heading"].ToString().Should().Be("Approve");
        stored.Data[DecisionTasks.StateField].ToString().Should().Be(DecisionTasks.Answered);
        stored.Data[DecisionTasks.AnswerField].ToString().Should().Be("yes");
    }
}
