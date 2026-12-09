using barakoCMS.Core.Interfaces;
using barakoCMS.Events;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// <c>CreateTaskAction</c> with <c>Data.*</c> on a json field. Its parameters are text, so JSON text
/// for a field that holds a list or an object is stored as that list or object, never as the text.
/// A uniqueness rule that refuses the entry fails the action for good, with the rule's words. The
/// entry's id comes from the attempt's idempotency key, so a rerun of one attempt finds its task.
/// </summary>
[Collection("Integration2")]
public class CreateTaskActionJsonTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_entry_a_uniqueness_rule_refuses_fails_the_step_once_and_the_run_keeps_the_rules_words()
    {
        var held = new UniquenessRefusalRun(fixture);
        await held.StoreTypeAsync();
        await held.StoreEntryAsync("B-1");

        var attempt = await held.RunStepAsync(
            "CreateTask", new() { ["ContentType"] = held.Type, ["Title"] = "Follow up", ["Data.Badge"] = "B-1" }, await held.StoreSubjectAsync());

        held.ShouldBeRefusedOnce(attempt);
        using var scope = fixture.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IDocumentSession>()
            .Query<Content>().CountAsync(c => c.ContentType == held.Type, Ct)).Should().Be(1, "the refused entry is not written");
    }

    [Fact]
    public async Task A_write_another_write_of_the_values_has_not_finished_is_still_thrown_so_the_step_is_retried()
    {
        var writer = Substitute.For<IContentWriter>();
        writer.CreateAsync(default!, default).ThrowsAsyncForAnyArgs(
            ContentUniquenessException.InProgress("task", UniquenessRefusalRun.Rule, whenState: null));
        var session = Substitute.For<IDocumentSession>();
        var action = new CreateTaskAction(session, NullLogger<CreateTaskAction>.Instance, writer);

        var act = async () => await action.RunAsync(
            new() { ["ContentType"] = "task", ["Title"] = "Follow up" }, new Content { Id = Guid.NewGuid(), ContentType = "order" }, Ct);

        (await act.Should().ThrowAsync<ContentUniquenessException>()).Which.IsInProgress.Should().BeTrue();
        await session.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Theory]
    [InlineData("json", "[{\"Code\":\"PARA\",\"Quantity\":2}]", true)]
    [InlineData("object", "{\"Ward\":\"A\"}", false)]
    [InlineData("array", "[1,2]", true)]
    public async Task JSON_text_for_a_json_field_is_stored_as_the_list_or_object_it_holds(string fieldType, string value, bool list)
    {
        var (result, created) = await RunAsync(fieldType, value);

        result.Succeeded.Should().BeTrue(result.Error);
        if (list)
        {
            created!.Data["Body"].Should().BeAssignableTo<List<object>>();
        }
        else
        {
            created!.Data["Body"].Should().BeAssignableTo<Dictionary<string, object>>().Which["Ward"].Should().Be("A");
        }
    }

    [Fact]
    public async Task Text_that_is_not_json_for_a_json_field_fails_the_action_and_creates_nothing()
    {
        var (result, created) = await RunAsync("json", "not json");

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse("the same text is refused the same way on a retry");
        result.Error.Should().Contain("Body").And.NotContain("not json");
        created.Should().BeNull();
    }

    [Fact]
    public async Task A_text_field_keeps_JSON_looking_text_as_text()
    {
        var (result, created) = await RunAsync("string", "[1,2]");

        result.Succeeded.Should().BeTrue(result.Error);
        created!.Data["Body"].Should().Be("[1,2]");
    }

    [Fact]
    public async Task A_template_mixing_JSON_with_a_value_cannot_add_keys_to_a_json_field()
    {
        var source = new Content { Id = Guid.NewGuid(), Data = new() { ["Name"] = "x\",\"admin\":true,\"y\":\"" } };

        var (result, created) = await RunAsync("json", "{\"note\":\"{{data.Name}}\"}", source);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
        result.Error.Should().Contain("Body").And.NotContain("admin");
        created.Should().BeNull();
    }

    private async Task<(WorkflowActionResult Result, Content? Created)> RunAsync(string fieldType, string value, Content? source = null)
    {
        var template = source is null ? "{{data.Src}}" : value;
        source ??= SourceHolding(value);
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        var tenant = "create-task-json-" + Guid.NewGuid().ToString("n")[..8];
        var type = "doc" + Guid.NewGuid().ToString("n")[..8];

        await using (var seed = store.LightweightSession(tenant))
        {
            seed.Store(new ContentTypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = type,
                DisplayName = type,
                Fields = [new FieldDefinition { Name = "Body", DisplayName = "Body", Type = fieldType }],
            });
            await seed.SaveChangesAsync(Ct);
        }

        WorkflowActionResult result;
        await using (var session = store.LightweightSession(tenant))
        {
            var writer = new ContentWriter(session, new ContentSourcingPolicyService(session), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            var action = new CreateTaskAction(session, NullLogger<CreateTaskAction>.Instance, writer);

            var subject = source;
            subject.ContentType = "Order";
            subject.LastModifiedBy = Guid.NewGuid();
            result = await action.RunAsync(
                ActionParameters.Resolve(
                    "CreateTask",
                    new Dictionary<string, string> { ["ContentType"] = type, ["Title"] = "T", ["Data.Body"] = template },
                    subject),
                subject,
                Ct);
        }

        await using var read = store.QuerySession(tenant);
        return (result, await read.Query<Content>().FirstOrDefaultAsync(c => c.ContentType == type, Ct));
    }

    /// <summary>An entry whose Src field holds the list or object <paramref name="value"/> reads as, or the text if it is not one.</summary>
    private static Content SourceHolding(string value) => new()
    {
        Id = Guid.NewGuid(),
        Data = new() { ["Src"] = barakoCMS.Core.Validation.JsonTextFields.TryRead(value, out var read) ? read : value },
    };

    [Fact]
    public async Task A_second_run_of_one_attempt_creates_no_second_task_and_names_the_same_entry()
    {
        var type = await StoreChoreTypeAsync();
        var source = Subject();
        var key = "run-a-0-" + Guid.NewGuid().ToString("n");

        var first = await RunKeyedAsync(KeyedParameters(type, key), source);
        var second = await RunKeyedAsync(KeyedParameters(type, key), source);

        first.Succeeded.Should().BeTrue(first.Error);
        second.Succeeded.Should().BeTrue(second.Error);
        var tasks = await TasksAsync(type);
        tasks.Should().ContainSingle();
        tasks[0].Id.Should().Be(DeterministicId.From(key), "the id comes from the key, so every rerun names the same entry");
    }

    [Fact]
    public async Task A_different_key_creates_a_second_task()
    {
        var type = await StoreChoreTypeAsync();
        var source = Subject();

        (await RunKeyedAsync(KeyedParameters(type, "key-one-" + Guid.NewGuid().ToString("n")), source)).Succeeded.Should().BeTrue();
        (await RunKeyedAsync(KeyedParameters(type, "key-two-" + Guid.NewGuid().ToString("n")), source)).Succeeded.Should().BeTrue();

        var tasks = await TasksAsync(type);
        tasks.Should().HaveCount(2);
        tasks.Select(t => t.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_rerun_on_a_type_with_a_uniqueness_rule_succeeds_instead_of_failing_on_the_task_it_made()
    {
        var type = await StoreChoreTypeAsync(unique: true);
        var source = Subject();
        var key = "run-u-0-" + Guid.NewGuid().ToString("n");
        var parameters = KeyedParameters(type, key);
        parameters["Data.Badge"] = "B-1";

        var first = await RunKeyedAsync(parameters, source);
        var rerun = await RunKeyedAsync(parameters, source);
        var another = await RunKeyedAsync(new(parameters) { ["IdempotencyKey"] = "other-" + Guid.NewGuid().ToString("n") }, source);

        first.Succeeded.Should().BeTrue(first.Error);
        rerun.Succeeded.Should().BeTrue(rerun.Error);
        another.Succeeded.Should().BeFalse("another attempt with the same badge is still refused by the rule");
        another.Retryable.Should().BeFalse();
        (await TasksAsync(type)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_call_with_no_key_creates_a_task_each_time()
    {
        var type = await StoreChoreTypeAsync();
        var source = Subject();
        var parameters = new Dictionary<string, string> { ["ContentType"] = type, ["Title"] = "Follow up" };

        (await RunKeyedAsync(parameters, source)).Succeeded.Should().BeTrue();
        (await RunKeyedAsync(parameters, source)).Succeeded.Should().BeTrue();

        (await TasksAsync(type)).Should().HaveCount(2);
    }

    [Fact]
    public async Task An_entry_of_another_type_under_the_id_is_a_permanent_failure_and_no_task_is_made()
    {
        var type = await StoreChoreTypeAsync();
        var other = await StoreChoreTypeAsync();
        var key = "run-o-0-" + Guid.NewGuid().ToString("n");
        var source = Subject();
        await StoreEntryAsync(DeterministicId.From(key), other, RunOf(key));

        var result = await RunKeyedAsync(KeyedParameters(type, key), source);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
        result.Error.Should().Contain("not made by this action");
        (await TasksAsync(type)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_of_the_type_made_by_another_run_under_the_id_is_a_permanent_failure()
    {
        var type = await StoreChoreTypeAsync();
        var key = "run-s-0-" + Guid.NewGuid().ToString("n");
        await StoreEntryAsync(DeterministicId.From(key), type, Guid.NewGuid());

        var result = await RunKeyedAsync(KeyedParameters(type, key), Subject());

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
        result.Error.Should().Contain("not made by this action");
        (await TasksAsync(type)).Should().ContainSingle("only the stranger's entry is there");
    }

    [Fact]
    public async Task A_rerun_succeeds_when_the_step_sets_Data_SourceContentId_itself()
    {
        var type = await StoreChoreTypeAsync();
        var key = "run-d-0-" + Guid.NewGuid().ToString("n");
        var parameters = KeyedParameters(type, key);
        parameters["Data.SourceContentId"] = "chosen-by-the-step";

        var first = await RunKeyedAsync(parameters, Subject());
        var rerun = await RunKeyedAsync(parameters, Subject());

        first.Succeeded.Should().BeTrue(first.Error);
        rerun.Succeeded.Should().BeTrue(rerun.Error, "the rerun may come from an entry that reads differently now");
        var tasks = await TasksAsync(type);
        tasks.Should().ContainSingle();
        tasks[0].Data["SourceContentId"].Should().Be("chosen-by-the-step");
    }

    [Fact]
    public async Task A_stream_with_no_document_at_the_id_is_a_retryable_failure_and_no_task_is_made()
    {
        var type = await StoreChoreTypeAsync();
        var key = "run-c-0-" + Guid.NewGuid().ToString("n");
        await StoreStrayStreamAsync(DeterministicId.From(key));

        var result = await RunKeyedAsync(KeyedParameters(type, key), Subject());

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeTrue();
        result.Error.Should().Contain("already exists");
        (await TasksAsync(type)).Should().BeEmpty();
    }

    [Fact]
    public void The_action_says_it_honours_the_key_so_a_lapsed_lease_reruns_it()
    {
        using var scope = fixture.Services.CreateScope();
        ActivatorUtilities.CreateInstance<CreateTaskAction>(scope.ServiceProvider).HonoursIdempotencyKey.Should().BeTrue();
    }

    private static Dictionary<string, string> KeyedParameters(string type, string key) => new()
    {
        ["ContentType"] = type,
        ["Title"] = "Follow up",
        ["IdempotencyKey"] = key,
        ["RunId"] = RunOf(key).ToString(),
    };

    /// <summary>The run an attempt belongs to: the same on every rerun of the key.</summary>
    private static Guid RunOf(string key) => DeterministicId.From("run:" + key);

    private static Content Subject() => new() { Id = Guid.NewGuid(), ContentType = "Order", LastModifiedBy = Guid.NewGuid() };

    private async Task<WorkflowActionResult> RunKeyedAsync(Dictionary<string, string> parameters, Content subject)
    {
        using var scope = fixture.Services.CreateScope();
        var action = ActivatorUtilities.CreateInstance<CreateTaskAction>(scope.ServiceProvider);
        return await action.RunAsync(parameters, subject, Ct);
    }

    private async Task<IReadOnlyList<Content>> TasksAsync(string type)
    {
        using var scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IDocumentSession>()
            .Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct);
    }

    /// <summary>An entry made through the writer under a fixed id, as a stranger's would be.</summary>
    private async Task StoreEntryAsync(Guid id, string type, Guid madeByRun)
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var entry = await scope.ServiceProvider.GetRequiredService<IContentWriter>().CreateAsync(
            new ContentCreated(
                id, type, new Dictionary<string, object> { ["Title"] = "Other" },
                ContentStatus.Draft, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow),
            Ct);
        entry.SourceRunId = madeByRun;
        session.Store(entry);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>An event stream under the id with no entry document, as a half-finished write leaves.</summary>
    private async Task StoreStrayStreamAsync(Guid id)
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Events.StartStream(id, new StrayEvent(id));
        await session.SaveChangesAsync(Ct);
    }

    private sealed record StrayEvent(Guid Id);

    private async Task<string> StoreChoreTypeAsync(bool unique = false)
    {
        var name = "chore" + Guid.NewGuid().ToString("n")[..10];
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = name,
            DisplayName = name,
            Fields =
            [
                new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" },
                new FieldDefinition { Name = "Badge", DisplayName = "Badge", Type = "string" },
            ],
            Uniqueness = unique ? [new UniquenessRule { Name = "OneHolderPerBadge", Fields = ["Badge"] }] : [],
        });
        await session.SaveChangesAsync(Ct);
        return name;
    }
}
