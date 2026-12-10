using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Features.Workflows.Outbox;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1268, slice 2: what a Publish step that resumes on a callback stores. The message holds a
/// reference and stand-ins and never the id, a step without <c>ResumeOn</c> stores what it always has, and
/// a send that minted a new address is a new message.
/// </summary>
[Collection("Integration2")]
public class PublishCallbackActionTests(IntegrationTestFixture fixture)
{
    private const string Tenant = "publish-callback-action";
    private const string Route = "https://cms.example.test/api/workflow-callbacks/publish-callback-action";
    private const string Payload = """{"title":"{{data.Title}}","notify":"{{callback.url}}","callbackId":"{{callback.id}}"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => fixture.Services.GetRequiredService<IDocumentStore>();

    private async Task<string> StoreTypeAsync()
    {
        var type = $"{Tenant}-{Guid.NewGuid():N}"[..40];
        await using var session = Store.LightweightSession(Tenant);
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            Fields = [new FieldDefinition { Name = "Title", Type = "text", Sensitivity = SensitivityLevel.Public }],
        });
        await session.SaveChangesAsync(Ct);
        return type;
    }

    private static Content Entry(string type, string title = "hello") => new()
    {
        Id = Guid.NewGuid(),
        ContentType = type,
        Status = ContentStatus.Published,
        Sensitivity = SensitivityLevel.Public,
        Data = new Dictionary<string, object> { ["Title"] = title },
    };

    private static Dictionary<string, string> Parameters(Guid runId, string payload = Payload, bool resume = true, string key = "run-0")
    {
        var parameters = new Dictionary<string, string>
        {
            ["Url"] = "https://receiver.example/in",
            ["Topic"] = "articles",
            ["MessageType"] = "article.published",
            ["Payload"] = payload,
            ["IdempotencyKey"] = key,
            ["RunId"] = runId.ToString(),
            ["WorkflowId"] = Guid.NewGuid().ToString(),
        };
        if (resume)
        {
            parameters["ResumeOn"] = "callback";
            parameters["Timeout"] = "1h";
        }

        return parameters;
    }

    private static CallbackHandoff HandoffFor(string id, string nonce = "a-nonce")
    {
        return new CallbackHandoff(id, CallbackIds.Hash(id), DateTimeOffset.UtcNow.AddHours(1), $"{Route}/{id}")
        {
            Derived = new DerivedCallback(nonce, Route, 0),
        };
    }

    private static WorkflowContext ContextOf(Dictionary<string, string> parameters, Content entry, CallbackHandoff? handoff = null) => new()
    {
        Parameters = parameters,
        Content = entry,
        TriggerEvent = WorkflowEvents.Published,
        Ordinal = 0,
        TenantId = Tenant,
        Callback = handoff,
    };

    private async Task<(WorkflowActionResult Result, List<OutboxMessage> Staged)> RunAsync(WorkflowContext context)
    {
        var staging = new OutboxStaging { Holding = true };
        await using var session = Store.LightweightSession(Tenant);
        var result = await new PublishAction(session, staging, NullLogger<PublishAction>.Instance).RunAsync(context, Ct);
        return (result, staging.Messages);
    }

    [Fact]
    public async Task A_step_that_resumes_on_a_callback_parks_on_the_hash_and_stages_a_message_that_holds_no_id()
    {
        var type = await StoreTypeAsync();
        var id = CallbackIds.NewId();
        var runId = Guid.NewGuid();
        var handoff = HandoffFor(id);

        var (result, staged) = await RunAsync(ContextOf(Parameters(runId), Entry(type), handoff));

        result.Parked.Should().BeTrue(result.Error);
        result.Wait!.Kind.Should().Be(WorkflowWait.CallbackKind);
        result.Wait.Key.Should().Be(CallbackIds.Hash(id));
        var message = staged.Should().ContainSingle().Subject;
        message.RunId.Should().Be(runId);
        message.Callback.Should().NotBeNull();
        message.Callback!.Hash.Should().Be(CallbackIds.Hash(id));
        message.Callback.Nonce.Should().Be("a-nonce");
        message.Callback.Ordinal.Should().Be(0);
        message.Callback.Route.Should().Be(Route);
        message.Callback.ExpiresAt.Should().Be(handoff.ExpiresAt);

        var stored = JsonSerializer.Serialize(message);
        stored.Should().NotContain(id).And.NotContain($"{Route}/").And.NotContain("workflow-callbacks/publish-callback-action/");
        using var body = JsonDocument.Parse(message.Body);
        var payload = body.RootElement.GetProperty("payload");
        payload.GetProperty("notify").GetString().Should().Be(message.Callback.UrlHole);
        payload.GetProperty("callbackId").GetString().Should().Be(message.Callback.IdHole);
        payload.GetProperty("title").GetString().Should().Be("hello");
        message.Callback.UrlHole.Should().NotBe(message.Callback.IdHole).And.NotContain("{{");
    }

    [Fact]
    public async Task The_stand_ins_are_different_for_each_message_so_no_two_messages_share_one()
    {
        var type = await StoreTypeAsync();
        var first = (await RunAsync(ContextOf(Parameters(Guid.NewGuid()), Entry(type), HandoffFor(CallbackIds.NewId())))).Staged.Single();
        var second = (await RunAsync(ContextOf(Parameters(Guid.NewGuid()), Entry(type), HandoffFor(CallbackIds.NewId())))).Staged.Single();

        new[] { first.Callback!.UrlHole, first.Callback.IdHole, second.Callback!.UrlHole, second.Callback.IdHole }
            .Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task An_entry_whose_data_holds_the_text_of_a_hole_never_has_it_taken_for_one()
    {
        var type = await StoreTypeAsync();
        var entry = Entry(type, title: "{{callback.url}} and {{callback.id}}");

        var (result, staged) = await RunAsync(ContextOf(Parameters(Guid.NewGuid()), entry, HandoffFor(CallbackIds.NewId())));

        result.Parked.Should().BeTrue(result.Error);
        var message = staged.Single();
        using var body = JsonDocument.Parse(message.Body);
        var payload = body.RootElement.GetProperty("payload");
        payload.GetProperty("title").GetString().Should().Be("{{callback.url}} and {{callback.id}}", "it is the entry's text and stays text");
        payload.GetProperty("notify").GetString().Should().Be(message.Callback!.UrlHole, "only the hole the author wrote is a stand-in");
    }

    [Fact]
    public async Task A_send_that_minted_a_new_address_is_a_new_message_and_one_that_did_not_is_the_same_message()
    {
        var type = await StoreTypeAsync();
        var run = Guid.NewGuid();
        var oneId = CallbackIds.NewId();

        var first = (await RunAsync(ContextOf(Parameters(run), Entry(type), HandoffFor(oneId)))).Staged.Single();
        var again = (await RunAsync(ContextOf(Parameters(run), Entry(type), HandoffFor(oneId)))).Staged.Single();
        var minted = (await RunAsync(ContextOf(Parameters(run), Entry(type), HandoffFor(CallbackIds.NewId())))).Staged.Single();

        again.Id.Should().Be(first.Id, "the same address is the same message, as a re-run of the same attempt always was");
        minted.Id.Should().NotBe(first.Id, "a new address is a new message, so a store that skips a known id does not skip it");
    }

    [Fact]
    public async Task A_step_without_resumeOn_stores_the_message_it_always_has()
    {
        var type = await StoreTypeAsync();
        var runId = Guid.NewGuid();
        var parameters = Parameters(runId, payload: """{"title":"{{data.Title}}"}""", resume: false, key: "run-9-0");

        var (result, staged) = await RunAsync(ContextOf(parameters, Entry(type)));

        result.Succeeded.Should().BeTrue(result.Error);
        result.Parked.Should().BeFalse();
        var message = staged.Should().ContainSingle().Subject;
        message.Callback.Should().BeNull();
        message.Id.Should().Be(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("publish:run-9-0"))[..16]), "the id is the one the key alone gives");

        var expected = JsonSerializer.Serialize(new
        {
            messageId = message.Id,
            topic = "articles",
            messageType = "article.published",
            tenant = TenantScopes.SlugFor(Tenant),
            createdAt = message.CreatedAt,
            payload = new Dictionary<string, string> { ["title"] = "hello" },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        message.Body.Should().Be(expected, "the bytes of a step without ResumeOn are the ones it has always sent");
        message.Body.Should().NotContain("callback-url-").And.NotContain("callback-id-", "no stand-in is written when the step has no callback");
    }

    [Fact]
    public async Task A_payload_that_names_the_address_without_resumeOn_is_refused_when_the_step_runs()
    {
        var type = await StoreTypeAsync();

        var (result, staged) = await RunAsync(ContextOf(Parameters(Guid.NewGuid(), resume: false), Entry(type)));

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
        result.Error.Should().Contain("callback.url").And.Contain("ResumeOn");
        staged.Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_that_resumes_on_a_callback_is_refused_when_it_is_called_without_its_run()
    {
        var type = await StoreTypeAsync();
        var staging = new OutboxStaging { Holding = true };
        await using var session = Store.LightweightSession(Tenant);

        var result = await new PublishAction(session, staging, NullLogger<PublishAction>.Instance)
            .RunAsync(Parameters(Guid.NewGuid()), Entry(type), Ct);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain("runs only as a step of a run");
        staging.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_called_with_its_run_but_no_derived_address_refuses_and_stages_nothing()
    {
        var type = await StoreTypeAsync();
        var id = CallbackIds.NewId();
        var plain = new CallbackHandoff(id, CallbackIds.Hash(id), DateTimeOffset.UtcNow.AddHours(1), $"{Route}/{id}");

        var (result, staged) = await RunAsync(ContextOf(Parameters(Guid.NewGuid()), Entry(type), plain));

        result.Succeeded.Should().BeFalse();
        staged.Should().BeEmpty();
    }

    [Fact]
    public async Task The_second_half_of_a_step_that_waited_stages_no_second_message()
    {
        var type = await StoreTypeAsync();
        var resumed = new WorkflowContext
        {
            Parameters = Parameters(Guid.NewGuid()),
            Content = Entry(type),
            TriggerEvent = WorkflowEvents.Published,
            Ordinal = 0,
            Resumed = WorkflowResume.ConditionMet,
            Wait = new WorkflowWait { Kind = WorkflowWait.CallbackKind, Key = "k", ResumedBy = WorkflowResume.ConditionMet },
        };

        var (result, staged) = await RunAsync(resumed);

        result.Succeeded.Should().BeTrue(result.Error);
        result.Parked.Should().BeFalse();
        staged.Should().BeEmpty("the message of the first half was stored with the wait");
    }
}
