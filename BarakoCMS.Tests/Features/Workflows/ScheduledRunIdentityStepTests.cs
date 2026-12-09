using System.Text.Json;
using BarakoCMS.Tests.Features.Connectors;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// The steps of a run that acts as a user write only what that user may write, inside a Conditional
/// as at the top level, and what they create is attributed to them.
/// </summary>
/// <remarks>
/// The actions are run directly with a context that carries the user, as the runner does after its
/// own check of the user's rights. What is asked here is each step's own answer for each entry.
/// </remarks>
[Collection("Integration1")]
public class ScheduledRunIdentityStepTests(IntegrationTestFixture factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Content Subject = new()
    {
        Id = Guid.NewGuid(), ContentType = "subject", Data = new() { ["Priority"] = "High" },
    };

    private const string AlwaysTrue = "{{data.Priority}} == \"High\"";

    private static WorkflowContext ContextOf(Dictionary<string, string> parameters, Guid? runAs) => new()
    {
        Parameters = parameters, Content = Subject, TriggerEvent = WorkflowEvents.Schedule, TenantId = "default", RunAs = runAs,
    };

    private async Task<Guid> UserAsync(string type, params (string Rule, PermissionRule Value)[] rules)
    {
        var permission = new ContentTypePermission { ContentTypeSlug = type };
        foreach (var (rule, value) in rules)
        {
            switch (rule)
            {
                case "read": permission.Read = value; break;
                case "create": permission.Create = value; break;
                case "update": permission.Update = value; break;
                default: permission.Transitions[rule] = value; break;
            }
        }

        var role = new Role
        {
            Id = Guid.NewGuid(), Name = "st" + Guid.NewGuid().ToString("n")[..10],
            SystemCapabilities = [SystemCapabilities.ViewSensitive],
            Permissions = [permission],
        };
        var user = new User { Id = Guid.NewGuid(), Username = role.Name, Email = role.Name + "@example.com", RoleIds = [role.Id] };
        await using var session = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(role);
        session.Store(user);
        await session.SaveChangesAsync(Ct);
        return user.Id;
    }

    private static PermissionRule On(Dictionary<string, object>? conditions = null, params string[] writable) =>
        new() { Enabled = true, Conditions = conditions, WritableFields = writable.Length == 0 ? null : [.. writable] };

    private async Task<string> StoreTypeAsync(Action<ContentTypeDefinition>? shape = null)
    {
        var type = QueryKit.TypeName();
        var definition = new ContentTypeDefinition
        {
            Id = Guid.NewGuid(), Name = type, DisplayName = type,
            Fields =
            [
                new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" },
                new FieldDefinition { Name = "Notes", DisplayName = "Notes", Type = "string" },
                new FieldDefinition { Name = "Branch", DisplayName = "Branch", Type = "string" },
                new FieldDefinition { Name = "Secret", DisplayName = "Secret", Type = "string", Sensitivity = SensitivityLevel.Sensitive },
            ],
        };
        shape?.Invoke(definition);
        await using var session = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(definition);
        await session.SaveChangesAsync(Ct);
        return type;
    }

    private async Task<Guid> EntryAsync(string type, string? branch = null)
    {
        using var scope = factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var data = new Dictionary<string, object> { ["Title"] = "first", ["Notes"] = "first" };
        if (branch is not null) data["Branch"] = branch;

        var created = await scope.ServiceProvider.GetRequiredService<IContentCreator>().StageAsync(
            new ContentCreateRequest { ContentType = type, Data = data }, Guid.NewGuid(), batch: null, Ct);
        await session.SaveChangesAsync(Ct);
        return created.Id;
    }

    private async Task<Content> LoadAsync(Guid id)
    {
        await using var session = factory.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return (await session.LoadAsync<Content>(id, Ct))!;
    }

    private async Task<WorkflowActionResult> UpdateAsync(string type, Guid target, string field, string value, Guid? runAs)
    {
        using var scope = factory.Services.CreateScope();
        var action = ActivatorUtilities.CreateInstance<UpdateFieldAction>(scope.ServiceProvider);
        return await action.RunAsync(ContextOf(new()
        {
            ["TargetId"] = target.ToString(), ["ContentType"] = type, ["Field"] = field, ["Value"] = value,
        }, runAs), Ct);
    }

    private static string TitleOf(Content c) => c.Data["Title"]?.ToString() ?? "";

    [Fact]
    public async Task An_update_by_a_user_without_the_update_right_is_refused_and_the_same_step_as_the_system_is_not()
    {
        var type = await StoreTypeAsync();
        var entry = await EntryAsync(type);
        var reader = await UserAsync(type, ("read", On()));

        var refused = await UpdateAsync(type, entry, "Title", "changed", reader);
        var asSystem = await UpdateAsync(type, entry, "Title", "by the system", runAs: null);

        refused.Succeeded.Should().BeFalse();
        refused.Retryable.Should().BeFalse();
        refused.Error.Should().Contain("The user this workflow runs as can no longer update");
        asSystem.Succeeded.Should().BeTrue(asSystem.Error);
        TitleOf(await LoadAsync(entry)).Should().Be("by the system");
    }

    [Fact]
    public async Task An_update_is_judged_against_each_entry_so_a_rule_condition_lets_one_through_and_not_the_other()
    {
        var type = await StoreTypeAsync();
        var north = await EntryAsync(type, "A");
        var south = await EntryAsync(type, "B");
        var user = await UserAsync(type, ("read", On()),
            ("update", On(new() { ["Branch"] = new Dictionary<string, object> { ["_eq"] = "A" } })));

        var allowed = await UpdateAsync(type, north, "Title", "changed", user);
        var refused = await UpdateAsync(type, south, "Title", "changed", user);

        allowed.Succeeded.Should().BeTrue(allowed.Error);
        TitleOf(await LoadAsync(north)).Should().Be("changed");
        refused.Succeeded.Should().BeFalse();
        refused.Error.Should().Contain("can no longer update");
        TitleOf(await LoadAsync(south)).Should().Be("first");
    }

    [Fact]
    public async Task An_update_may_write_only_the_fields_of_the_update_field_set()
    {
        var type = await StoreTypeAsync();
        var entry = await EntryAsync(type);
        var user = await UserAsync(type, ("read", On()), ("update", On(null, "Title")));

        var title = await UpdateAsync(type, entry, "Title", "changed", user);
        var notes = await UpdateAsync(type, entry, "data.Notes", "changed", user);

        title.Succeeded.Should().BeTrue(title.Error);
        notes.Succeeded.Should().BeFalse();
        notes.Error.Should().Contain("may no longer write the field 'Notes'");
        (await LoadAsync(entry)).Data["Notes"]?.ToString().Should().Be("first");
    }

    [Fact]
    public async Task A_status_write_on_a_type_with_a_lifecycle_is_refused_as_a_request_to_change_status_is()
    {
        var type = await StoreTypeAsync(d => d.Lifecycle = new LifecycleDefinition
        {
            States = ["Waiting", "Done"], InitialState = "Waiting",
            Transitions = [new StateTransition { Name = "Call", From = "Waiting", To = "Done" }],
        });
        var entry = await EntryAsync(type);
        var user = await UserAsync(type, ("read", On()), ("update", On()), ("Call", On()));

        var result = await UpdateAsync(type, entry, "Status", "Published", user);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
        result.Error.Should().Contain("changes status through a Transition");
        (await LoadAsync(entry)).Status.Should().Be(ContentStatus.Draft);
    }

    private async Task<(string Type, Guid Weak, Guid Strong)> TicketAsync()
    {
        var type = await StoreTypeAsync(d => d.Lifecycle = new LifecycleDefinition
        {
            States = ["Waiting", "Done"], InitialState = "Waiting",
            Transitions = [new StateTransition { Name = "Call", From = "Waiting", To = "Done" }],
        });
        var weak = await UserAsync(type, ("read", On()));
        var strong = await UserAsync(type, ("read", On()), ("Call", On()));
        return (type, weak, strong);
    }

    private static Dictionary<string, string> MoveOf(string type, Guid entry) =>
        new() { ["Target"] = entry.ToString(), ["ContentType"] = type, ["Transition"] = "Call" };

    private async Task<WorkflowActionResult> MoveAsync(string type, Guid entry, Guid runAs, bool insideConditional)
    {
        using var scope = factory.Services.CreateScope();
        if (!insideConditional)
        {
            return await ActivatorUtilities.CreateInstance<TransitionAction>(scope.ServiceProvider)
                .RunAsync(ContextOf(MoveOf(type, entry), runAs), Ct);
        }

        var branch = JsonSerializer.Serialize(new[] { new { Type = "Transition", Parameters = MoveOf(type, entry) } });
        return await ActivatorUtilities.CreateInstance<ConditionalAction>(scope.ServiceProvider)
            .RunAsync(ContextOf(new() { ["Condition"] = AlwaysTrue, ["ThenActions"] = branch }, runAs), Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_transition_by_a_user_without_the_transition_right_is_refused_at_the_top_and_inside_a_conditional(bool inside)
    {
        var (type, weak, _) = await TicketAsync();
        var entry = await EntryAsync(type);

        var result = await MoveAsync(type, entry, weak, inside);

        result.Succeeded.Should().BeFalse();
        (await LoadAsync(entry)).LifecycleState.Should().Be("Waiting");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_transition_by_a_user_with_the_right_moves_the_entry_as_that_user_at_the_top_and_inside_a_conditional(bool inside)
    {
        var (type, _, strong) = await TicketAsync();
        var entry = await EntryAsync(type);

        var result = await MoveAsync(type, entry, strong, inside);

        result.Succeeded.Should().BeTrue(result.Error);
        var moved = await LoadAsync(entry);
        moved.LifecycleState.Should().Be("Done");
        moved.LastModifiedBy.Should().Be(strong);
    }

    private async Task<WorkflowActionResult> CreateAsync(string type, Guid? runAs, bool insideConditional, string secret)
    {
        using var scope = factory.Services.CreateScope();
        var parameters = new Dictionary<string, string>
        {
            ["ContentType"] = type, ["Data.Title"] = "made", ["Data.Secret"] = secret,
        };
        if (!insideConditional)
        {
            return await ActivatorUtilities.CreateInstance<CreateContentAction>(scope.ServiceProvider)
                .RunAsync(ContextOf(parameters, runAs), Ct);
        }

        var branch = JsonSerializer.Serialize(new[] { new { Type = "CreateContent", Parameters = parameters } });
        return await ActivatorUtilities.CreateInstance<ConditionalAction>(scope.ServiceProvider)
            .RunAsync(ContextOf(new() { ["Condition"] = AlwaysTrue, ["ThenActions"] = branch }, runAs), Ct);
    }

    private async Task<List<Content>> EntriesOfAsync(string type)
    {
        await using var session = factory.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return [.. await session.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct)];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_entry_created_by_a_run_that_acts_as_a_user_is_theirs_at_the_top_and_inside_a_conditional(bool inside)
    {
        var type = await StoreTypeAsync();
        var user = await UserAsync(type, ("read", On()), ("create", On()));

        var result = await CreateAsync(type, user, inside, "classified");

        result.Succeeded.Should().BeTrue(result.Error);
        var created = await EntriesOfAsync(type);
        created.Should().ContainSingle().Which.CreatedBy.Should().Be(user);
    }

    [Fact]
    public async Task A_create_keeps_a_sensitive_field_the_user_may_write_and_drops_one_their_role_may_not()
    {
        var type = await StoreTypeAsync();
        var mayWrite = await UserAsync(type, ("read", On()), ("create", On()));
        var role = new Role
        {
            Id = Guid.NewGuid(), Name = "sw" + Guid.NewGuid().ToString("n")[..10],
            Permissions = [new ContentTypePermission { ContentTypeSlug = type, Create = On() }],
        };
        var plain = new User { Id = Guid.NewGuid(), Username = role.Name, Email = role.Name + "@example.com", RoleIds = [role.Id] };
        await using (var session = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(role);
            session.Store(plain);
            await session.SaveChangesAsync(Ct);
        }

        (await CreateAsync(type, mayWrite, insideConditional: false, "kept")).Succeeded.Should().BeTrue();
        (await CreateAsync(type, plain.Id, insideConditional: false, "dropped")).Succeeded.Should().BeTrue();

        var entries = await EntriesOfAsync(type);
        entries.Should().HaveCount(2);
        entries.Single(e => e.CreatedBy == mayWrite).Data["Secret"]?.ToString().Should().Be("kept");
        entries.Single(e => e.CreatedBy == plain.Id).Data.ContainsKey("Secret").Should().BeFalse();
    }

    private sealed class Recorder : IWorkflowAction
    {
        public string Type => "Record";

        public WorkflowContext? Seen { get; private set; }

        public bool CalledPlain { get; private set; }

        public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct)
        {
            CalledPlain = true;
            return Task.FromResult(WorkflowActionResult.Success());
        }

        public Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct)
        {
            Seen = context;
            return Task.FromResult(WorkflowActionResult.Success());
        }
    }

    private static async Task<Recorder> ConditionalRunAsync(Guid? runAs)
    {
        var recorder = new Recorder();
        var services = new Mock<IServiceProvider>();
        services.Setup(x => x.GetService(typeof(IEnumerable<IWorkflowAction>))).Returns(new List<IWorkflowAction> { recorder });
        var action = new ConditionalAction(services.Object, NullLogger<ConditionalAction>.Instance);
        var parameters = new Dictionary<string, string>
        {
            ["Condition"] = "{{data.Priority}} == \"High\"",
            ["ThenActions"] = JsonSerializer.Serialize(new[] { new { Type = "Record", Parameters = new Dictionary<string, string> { ["Note"] = "x" } } }),
        };
        var context = new WorkflowContext
        {
            Parameters = parameters,
            Content = new Content { Id = Guid.NewGuid(), Data = new() { ["Priority"] = "High" } },
            TriggerEvent = WorkflowEvents.Schedule, TenantId = "default", Ordinal = 3, RunAs = runAs,
        };

        (await action.RunAsync(context, Ct)).Succeeded.Should().BeTrue();
        return recorder;
    }

    [Fact]
    public async Task A_conditional_hands_the_run_as_user_and_the_rest_of_its_context_to_a_child()
    {
        var user = Guid.NewGuid();

        var recorder = await ConditionalRunAsync(user);

        recorder.Seen.Should().NotBeNull();
        recorder.Seen!.RunAs.Should().Be(user);
        recorder.Seen.Ordinal.Should().Be(3);
        recorder.Seen.TenantId.Should().Be("default");
        recorder.Seen.TriggerEvent.Should().Be(WorkflowEvents.Schedule);
        recorder.Seen.Parameters.Should().ContainKey("Note");
        recorder.CalledPlain.Should().BeFalse();
    }

    [Fact]
    public async Task A_conditional_of_a_run_that_acts_as_nobody_calls_a_child_as_it_always_did()
    {
        var recorder = await ConditionalRunAsync(runAs: null);

        recorder.CalledPlain.Should().BeTrue();
        recorder.Seen.Should().BeNull();
    }
}
