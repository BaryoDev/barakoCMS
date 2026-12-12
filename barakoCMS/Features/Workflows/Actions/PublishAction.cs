using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Features.Workflows.Outbox;
using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Publishes a message about an entry to a service outside the CMS, through the outbox.
/// </summary>
/// <remarks>
/// The action does not make the call. It writes an <see cref="OutboxMessage"/> that is saved with the
/// run's record of the action, and the action succeeds once the message is stored. A sender delivers
/// it afterwards, signed, and retries when the receiver is down. See <see cref="OutboxSender"/>.
///
/// What is sent is what <c>Payload</c> names, nothing else: a JSON object of text values whose
/// placeholders are limited to <see cref="PublishPayload"/>'s allowlist. A field that is not Public is
/// refused when the workflow is saved, and checked again here, since the type can change after the save.
///
/// A step with <c>ResumeOn: callback</c> parks the run once its message is stored, and the run goes on when
/// the receiver posts to the one-time address the message carries. The id of that address is never
/// stored: the message holds <see cref="OutboxCallback"/>, a reference the sender derives the id from at
/// send time, and the payload's <c>{{callback.url}}</c> and <c>{{callback.id}}</c> are held in the stored
/// body as stand-ins until then. The run resumes with no outputs, since a message declares none to read.
/// A message that is never delivered leaves the run parked until its <c>Timeout</c>. <c>Timeout</c> and
/// <c>OnTimeout</c> work as on a Request step. A step without <c>ResumeOn</c> stores the message it always has.
/// </remarks>
[WorkflowActionMetadata(
    Description = "Publish a message to an outside service through a signed, retried outbox. Only the fields the Payload names are sent",
    Group = WorkflowActionGroup.Delivery,
    RequiredParameters = new[] { "Url", "Topic", "MessageType", "Payload" },
    OptionalParameters = new[] { "Secret", "ResumeOn", "Timeout", "OnTimeout" },
    SelfResolvedParameters = new[] { "OnTimeout" },
    ExampleJson = @"{""Type"":""Publish"",""Parameters"":{""Url"":""https://example.com/events"",""Topic"":""articles"",""MessageType"":""article.published"",""Payload"":""{\""id\"":\""{{id}}\"",\""title\"":\""{{data.Title}}\""}"",""Secret"":""a shared secret, optional""}}"
)]
internal class PublishAction : IWorkflowAction
{
    private static readonly JsonSerializerOptions EnvelopeJson = new(JsonSerializerDefaults.Web);

    private readonly IDocumentSession _session;
    private readonly OutboxStaging _staging;
    private readonly ILogger<PublishAction> _logger;
    private readonly IServiceProvider? _services;

    public PublishAction(
        IDocumentSession session, OutboxStaging staging, ILogger<PublishAction> logger, IServiceProvider? services = null)
    {
        _session = session;
        _staging = staging;
        _logger = logger;
        _services = services;
    }

    /// <inheritdoc />
    public string Type => "Publish";

    public bool HonoursIdempotencyKey => true;

    // The message is stored and the outbox sender never lists a scratch tenant.
    public bool SafeInConfigTest => true;

    /// <inheritdoc />
    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
        => CallbackSteps.RefuseOutsideARun(Type, parameters) is { } refused
            ? Task.FromResult(refused)
            : QueueAsync(parameters, content, null, ct);

    /// <inheritdoc />
    public async Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct)
    {
        if (!CallbackAttempts.NamesResumeOn(Type, context.Parameters))
        {
            return await QueueAsync(context.Parameters, context.Content, null, ct);
        }

        return await CallbackSteps.PrepareToSendAsync(Type, context, _services, ct) is { } result
            ? result
            : await QueueAsync(context.Parameters, context.Content, context.Callback, ct);
    }

    /// <summary>Stores the message, and with a callback address parks the run on it.</summary>
    private async Task<WorkflowActionResult> QueueAsync(
        Dictionary<string, string> parameters, barakoCMS.Models.Content content, CallbackHandoff? handoff, CancellationToken ct)
    {
        var (message, refusal) = await BuildAsync(parameters, content, handoff, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (_staging.Holding)
        {
            _staging.Messages.Add(message!);
        }
        else
        {
            _session.Store(message!);
            await _session.SaveChangesAsync(ct);
        }

        _logger.LogInformation("Queued outbox message {MessageId} for topic {Topic}", message!.Id, message.Topic);
        return handoff is null ? WorkflowActionResult.Success() : WorkflowActionResult.Park(CallbackSteps.WaitFor(handoff));
    }

    /// <summary>The message the step queues, or the reason it queues none.</summary>
    private async Task<(OutboxMessage? Message, WorkflowActionResult? Refusal)> BuildAsync(
        Dictionary<string, string> parameters, barakoCMS.Models.Content content, CallbackHandoff? handoff, CancellationToken ct)
    {
        var url = parameters.GetValueOrDefault("Url");
        var topic = parameters.GetValueOrDefault("Topic");
        var messageType = parameters.GetValueOrDefault("MessageType");

        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(topic) || string.IsNullOrWhiteSpace(messageType))
        {
            return (null, WorkflowActionResult.PermanentFailure("Publish needs a Url, a Topic and a MessageType."));
        }

        if (content.Sensitivity != SensitivityLevel.Public)
        {
            return (null, WorkflowActionResult.PermanentFailure("The entry is not Public, so nothing from it is published."));
        }

        if (handoff is not null && (handoff.Derived is null || !Guid.TryParse(parameters.GetValueOrDefault("RunId"), out _)))
        {
            return (null, WorkflowActionResult.PermanentFailure("The callback address of this step was not derived for a run."));
        }

        var (template, refusal) = await CheckedPayloadAsync(parameters, content, handoff is not null, ct);
        if (template is null)
        {
            return (null, refusal);
        }

        var callback = handoff is null ? null : NewCallback(handoff);
        var payload = new Dictionary<string, string>(template.Count, StringComparer.Ordinal);
        foreach (var (name, value) in template)
        {
            var held = callback is null ? value : HoldCallbackHoles(value, callback);
            payload[name] = TemplateVariableExtractor.Resolve(held, content, TemplateValueEncoding.None);
        }

        return (NewMessage(parameters, content, url.Trim(), topic.Trim(), messageType.Trim(), payload, handoff, callback), null);
    }

    /// <summary>The payload's properties once checked against the allowlist and the entry's type, or the refusal.</summary>
    private async Task<(Dictionary<string, string>? Template, WorkflowActionResult? Refusal)> CheckedPayloadAsync(
        Dictionary<string, string> parameters, barakoCMS.Models.Content content, bool allowCallback, CancellationToken ct)
    {
        var (template, parseError) = PublishPayload.Parse(parameters.GetValueOrDefault(PublishPayload.PayloadParameter));
        if (template is null)
        {
            return (null, WorkflowActionResult.PermanentFailure(parseError!));
        }

        // By name ignoring case. An entry keeps the type as its writer spelled it ("timeEntry"), and
        // POST /api/content-types stores the name lowercased, so an exact match found no definition
        // and refused every payload that names a field.
        var definition = await _session.Query<ContentTypeDefinition>().FirstNamedAsync(content.ContentType, ct);

        var problems = PublishPayload.Problems(
            parameters[PublishPayload.PayloadParameter], definition is null ? [] : [definition], allowCallback);
        if (problems.Count > 0)
        {
            return (null, WorkflowActionResult.PermanentFailure("The payload cannot be published. " + string.Join(". ", problems)));
        }

        // No schema says which fields are Public, so there is no basis for sending any of them.
        if (definition is null && PublishPayload.Placeholders(template.Values, allowCallback).Fields.Count > 0)
        {
            return (null, WorkflowActionResult.PermanentFailure($"Content type '{content.ContentType}' has no definition, so its fields cannot be published."));
        }

        return (template, null);
    }

    private OutboxMessage NewMessage(
        Dictionary<string, string> parameters, barakoCMS.Models.Content content, string url, string topic, string messageType,
        Dictionary<string, string> payload, CallbackHandoff? handoff, OutboxCallback? callback)
    {
        var tenant = TenantScopes.SlugFor(_session.TenantId);
        var now = DateTimeOffset.UtcNow;
        var id = MessageId(parameters.GetValueOrDefault("IdempotencyKey"), handoff);

        return new OutboxMessage
        {
            Id = id,
            Tenant = tenant,
            RunId = Guid.TryParse(parameters.GetValueOrDefault("RunId"), out var runId) ? runId : null,
            WorkflowId = Guid.TryParse(parameters.GetValueOrDefault("WorkflowId"), out var workflowId) ? workflowId : null,
            ContentType = content.ContentType,
            ContentId = content.Id,
            Topic = topic,
            MessageType = messageType,
            Url = url,
            Secret = WebhookSigning.HasSecret(parameters) ? parameters[WebhookSigning.SecretParameter] : null,
            CreatedAt = now,
            NextAttemptAt = now,
            Callback = callback,
            Body = JsonSerializer.Serialize(new
            {
                messageId = id,
                topic,
                messageType,
                tenant,
                createdAt = now,
                payload,
            }, EnvelopeJson),
        };
    }

    /// <summary>
    /// The reference the sender derives the address from, and the stand-ins that mark where it goes. The
    /// stand-ins are random for each message and are put in before the entry's data is read, so a field
    /// that holds the text of a hole is never taken for one.
    /// </summary>
    private static OutboxCallback NewCallback(CallbackHandoff handoff) => new()
    {
        Nonce = handoff.Derived!.Nonce,
        Hash = handoff.Hash,
        Ordinal = handoff.Derived.Ordinal,
        ExpiresAt = handoff.ExpiresAt,
        Route = handoff.Derived.Route,
        UrlHole = "callback-url-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
        IdHole = "callback-id-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
    };

    private static string HoldCallbackHoles(string value, OutboxCallback callback) =>
        TemplateHoles.Replace(value, (name, format) =>
        {
            if (format is not null)
            {
                return null;
            }

            return name.Equals(PublishPayload.CallbackUrlName, StringComparison.OrdinalIgnoreCase) ? callback.UrlHole
                : name.Equals(PublishPayload.CallbackIdName, StringComparison.OrdinalIgnoreCase) ? callback.IdHole
                : null;
        });

    /// <summary>
    /// The runner's idempotency key as a message id, so a re-run of the same attempt queues the same
    /// message. A caller without one gets a new id each time. A step that resumes on a callback adds the
    /// hash of its address, so a send that minted a new address is a new message and is not skipped as one
    /// already stored.
    /// </summary>
    private static Guid MessageId(string? idempotencyKey, CallbackHandoff? handoff) =>
        string.IsNullOrWhiteSpace(idempotencyKey)
            ? Guid.NewGuid()
            : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(
                handoff is null ? "publish:" + idempotencyKey : $"publish:{idempotencyKey}:{handoff.Hash}"))[..16]);
}
