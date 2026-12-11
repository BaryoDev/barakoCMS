using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Public;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Workflow action plugin for sending HTTP POST requests to webhooks.
/// </summary>
/// <remarks>
/// With a <c>Secret</c> parameter every delivery is signed; see <see cref="WebhookSigning"/> and
/// <c>docs/webhooks.md</c>. With or without one, every delivery leaves a <see cref="WebhookDelivery"/>
/// behind saying what was sent and what came back. A <c>Connector</c> parameter names a connector of
/// the same tenant in place of <c>Url</c> and <c>Secret</c>: its base URL is the target and its
/// <c>SigningSecret</c> signs the delivery. In that case <c>Url</c> is not required.
///
/// A step with <c>ResumeOn: callback</c> sends, parks, and resumes when the receiver posts to the one-time
/// address the runner minted for the send. The address is added to the default body as
/// <c>callback: { url, id }</c> and goes nowhere else: not a header, not the delivery row, not the stored
/// answer, not a log line. The run resumes with no outputs. <c>Timeout</c> and <c>OnTimeout</c> work as on
/// a Request step. A step without <c>ResumeOn</c> sends the body and headers it always has.
/// </remarks>
[WorkflowActionMetadata(
    Description = "Send HTTP POST requests to external webhooks, signed when a Secret is set",
    Group = WorkflowActionGroup.Delivery,
    RequiredParameters = new[] { "Url" },
    OptionalParameters = new[] { "Secret", "Connector", "ResumeOn", "Timeout", "OnTimeout" },
    SelfResolvedParameters = new[] { "OnTimeout" },
    ExampleJson = @"{""Type"":""Webhook"",""Parameters"":{""Url"":""https://example.com/webhook"",""Secret"":""a shared secret, optional""}}"
)]
internal class WebhookAction : IWorkflowAction
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IDocumentSession _session;
    private readonly ISecretProtector _protector;
    private readonly OutboundAddressGuard _addressGuard;
    private readonly ILogger<WebhookAction> _logger;
    private readonly bool _allowInsecureSignedUrls;
    private readonly IConnectorSecretProtector? _connectorProtector;
    private readonly IServiceProvider? _services;

    /// <summary>The parameter that names a connector in place of a URL and a secret.</summary>
    public const string ConnectorParameter = "Connector";

    /// <summary>
    /// Creates a new WebhookAction.
    /// </summary>
    public WebhookAction(
        IHttpClientFactory httpClientFactory,
        IDocumentSession session,
        ISecretProtector protector,
        OutboundAddressGuard addressGuard,
        ILogger<WebhookAction> logger,
        IConfiguration? configuration = null,
        IConnectorSecretProtector? connectorProtector = null,
        IServiceProvider? services = null)
    {
        _services = services;
        _connectorProtector = connectorProtector;
        _httpClientFactory = httpClientFactory;
        _session = session;
        _protector = protector;
        _addressGuard = addressGuard;
        _logger = logger;
        _allowInsecureSignedUrls = WebhookSigning.AllowsInsecureSignedUrls(configuration);
    }

    /// <summary>How long the response body may take to arrive once the headers have.</summary>
    internal TimeSpan BodyTimeout { get; init; } = OutboundResilienceOptions.ResponseBodyAllowance;

    /// <inheritdoc />
    public string Type => "Webhook";

    public bool HonoursIdempotencyKey => true;

    // The request goes through the capture handler, and the address check does not look the name up.
    public bool SafeInConfigTest => true;

    /// <inheritdoc />
    /// <remarks>
    /// Every way a delivery can fail here is an expected outcome of a configured target rather than
    /// a defect, so each one is a reason on the result. They used to be log lines and nothing else,
    /// which is why a webhook could answer 500 for a week without the workflow looking unhealthy.
    /// </remarks>
    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
        => CallbackSteps.RefuseOutsideARun(Type, parameters) is { } refused
            ? Task.FromResult(refused)
            : SendAsync(parameters, content, null, null, ct);

    /// <inheritdoc />
    public async Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct)
    {
        if (!CallbackAttempts.NamesResumeOn(Type, context.Parameters))
        {
            return await SendAsync(context.Parameters, context.Content, null, null, ct);
        }

        return await CallbackSteps.PrepareToSendAsync(Type, context, _services, ct) is { } result
            ? result
            : await SendAsync(context.Parameters, context.Content, null, context.Callback, ct);
    }

    /// <summary>
    /// The same delivery, with the body and extra headers a build hook preset needs in place of the
    /// content payload. The address checks, the delivery row and the failure results are the
    /// webhook's own.
    /// </summary>
    internal Task<WorkflowActionResult> RunAsync(
        Dictionary<string, string> parameters, barakoCMS.Models.Content content, OutboundOverride? custom, CancellationToken ct)
        => SendAsync(parameters, content, custom, null, ct);

    private async Task<WorkflowActionResult> SendAsync(
        Dictionary<string, string> parameters, barakoCMS.Models.Content content, OutboundOverride? custom,
        CallbackHandoff? handoff, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(parameters.GetValueOrDefault(ConnectorParameter)))
        {
            var (resolved, refusal) = await ResolveConnectorAsync(parameters, ct);
            if (refusal is not null) return refusal;
            parameters = resolved!;
        }

        var url = parameters.GetValueOrDefault("Url");
        if (string.IsNullOrEmpty(url))
        {
            _logger.LogWarning("Webhook URL not provided. Skipping webhook action.");
            return WorkflowActionResult.PermanentFailure("No Url parameter was configured for this webhook action.");
        }

        var delivery = NewDelivery(parameters, redactedUrl: Redact(url));

        // Early, logged refusal for a URL that is obviously out of bounds. It is not the guard: the
        // address that gets dialled is checked again when the socket is opened, inside the client's
        // connect callback, which is the only check a changing DNS answer cannot get around.
        if (!await IsUrlSafeAsync(url, ct))
        {
            _logger.LogWarning("Webhook URL {Url} is not allowed (must be http/https to a non-internal host). Skipping webhook action.", Redact(url));
            // Permanent. A URL that is not http or https, or that resolves somewhere the guard
            // refuses, is the same on the fifth attempt as the first: it is a typo in the workflow,
            // not a provider having a bad afternoon.
            delivery.Error = "The URL is not allowed: it must be http or https to a non-internal host.";
            await RecordAsync(delivery, ct);
            return WorkflowActionResult.PermanentFailure(
                $"Webhook URL {Redact(url)} is not allowed: it must be http or https to a non-internal host.");
        }

        // Permanent, like a refused address: the scheme is in the workflow and a retry sends the same
        // one. The create endpoint refuses this first, so reaching it here means a definition saved
        // before the rule, or with the opt-in since turned off.
        if (WebhookSigning.IsInsecureSignedUrl(url, parameters, _allowInsecureSignedUrls, handoff is not null))
        {
            var reason = WebhookSigning.InsecureReason(handoff is not null);
            _logger.LogWarning("Webhook URL {Url} is http and the action holds a secret or a callback address. Skipping webhook action.", Redact(url));
            delivery.Error = reason;
            await RecordAsync(delivery, ct);
            return WorkflowActionResult.PermanentFailure($"Webhook to {Redact(url)} was not sent. {reason}");
        }

        var (secret, secretRefusal) = await UnprotectSecretAsync(parameters, url, delivery, ct);
        if (secretRefusal is not null) return secretRefusal;

        // From the session and never from the parameters, which a workflow author writes. The runner and
        // a Conditional's children build this action in a scope opened for the run's
        // tenant, so this is the partition the workflow fired in and the one the delivery row
        // is stored in. Marten's marker for the default partition goes out as "default". Read once,
        // so the body and the header carry one value.
        var tenant = TenantScopes.SlugFor(_session.TenantId);

        var timer = Stopwatch.StartNew();

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientNames.ExternalApi);
            var secrets = handoff is null ? null : CallbackAttempts.Secrets(handoff);

            using var request = await BuildRequestAsync(url, parameters, content, custom, handoff, secret, secrets, tenant, delivery, ct);

            // Headers only. The default completion option holds the whole body in memory before
            // returning, so the 4 KB cut below would apply after a receiver's 100 MB answer had
            // already been buffered.
            using var response = await SendCapturedAsync(client, request, tenant, ct);

            delivery.ResponseStatus = (int)response.StatusCode;
            var late = await ReadBodyWithinAllowanceAsync(response, delivery, url, secrets, timer, ct);
            if (late is not null) return late;

            timer.Stop();
            delivery.DurationMs = timer.ElapsedMilliseconds;
            await RecordAsync(delivery, ct);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Webhook successfully sent to {Url} for content {ContentId}", Redact(url), content.Id);
                return handoff is null
                    ? WorkflowActionResult.Success() with { ResponseStatus = (int)response.StatusCode }
                    : WorkflowActionResult.Park(CallbackSteps.WaitFor(handoff));
            }

            _logger.LogWarning("Webhook to {Url} returned status {StatusCode}", Redact(url), response.StatusCode);
            return WorkflowActionResult.Failure($"Webhook to {Redact(url)} returned status {(int)response.StatusCode}.") with { ResponseStatus = (int)response.StatusCode };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation is not a webhook failure. The broad catch below would have logged it as
            // an unexpected error and returned normally, so a cancelled run looked like a completed
            // one to everything upstream.
            throw;
        }
        catch (OutboundCircuitOpenException ex)
        {
            timer.Stop();

            // Retryable, so the durable queue comes back after its backoff instead of this attempt
            // adding to the load on a host that is failing. The message names the host only.
            _logger.LogWarning("Webhook to {Url} not sent: {Reason}", Redact(url), ex.Message);

            delivery.DurationMs = timer.ElapsedMilliseconds;
            delivery.Error = ex.Message;
            await RecordAsync(delivery, ct);

            return WorkflowActionResult.Failure($"Webhook to {Redact(url)} was not sent. {ex.Message}");
        }
        catch (HttpRequestException ex)
        {
            timer.Stop();

            // The exception is not attached, and the stack is passed separately. Logging the
            // exception object writes its Message, and a transport failure raised against a URL that
            // carries a token in its query can carry that URL, and with it the token, into whatever
            // aggregates the logs. The stack trace is the half worth keeping and contains no URL.
            _logger.LogError(
                "Failed to send webhook to {Url} ({Exception}). {Stack}",
                Redact(url), ex.GetType().Name, ex.StackTrace);

            delivery.DurationMs = timer.ElapsedMilliseconds;
            delivery.Error = $"The request could not be delivered ({ex.GetType().Name}).";
            await RecordAsync(delivery, ct);

            // The exception type, not its message. A transport failure names the host it could not
            // reach, and for a URL carrying a token in its query that message is the token.
            return WorkflowActionResult.Failure(
                $"Webhook to {Redact(url)} could not be delivered ({ex.GetType().Name}).");
        }
        catch (Exception ex)
        {
            timer.Stop();

            // Same reason as above. This catch is broader, so the exception is likelier to be one
            // whose message names the request it was made against.
            _logger.LogError(
                "Unexpected error while sending webhook to {Url} ({Exception}). {Stack}",
                Redact(url), ex.GetType().Name, ex.StackTrace);

            delivery.DurationMs = timer.ElapsedMilliseconds;
            delivery.Error = $"The request failed ({ex.GetType().Name}).";
            await RecordAsync(delivery, ct);

            return WorkflowActionResult.Failure(
                $"Webhook to {Redact(url)} failed unexpectedly ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// The request for one delivery: the body, the delivery, idempotency, timestamp, tenant and signature
    /// headers, and what the row records of them.
    /// </summary>
    private async Task<HttpRequestMessage> BuildRequestAsync(
        string url, Dictionary<string, string> parameters, barakoCMS.Models.Content content, OutboundOverride? custom,
        CallbackHandoff? handoff, string? secret, IReadOnlyCollection<string>? callbackSecrets, string tenant,
        WebhookDelivery delivery, CancellationToken ct)
    {
        // The trigger, so one URL behind several events can tell them apart. Null when the
        // caller is not the runner and did not say.
        var triggerEvent = parameters.GetValueOrDefault("TriggerEvent");

        var body = custom?.Body ?? await DefaultBodyAsync(content, tenant, triggerEvent, handoff, ct);

        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(body)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
            },
        };

        AddIdempotencyKey(request, parameters, handoff);

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        request.Headers.TryAddWithoutValidation(WebhookSigning.DeliveryHeader, delivery.Id.ToString());
        request.Headers.TryAddWithoutValidation(WebhookSigning.TimestampHeader, timestamp.ToString(CultureInfo.InvariantCulture));

        // A header the client cannot encode fails the whole send, and the body already says it.
        if (tenant.All(c => c is > ' ' and <= '~'))
        {
            request.Headers.TryAddWithoutValidation(WebhookSigning.TenantHeader, tenant);
        }

        foreach (var (name, value) in custom?.Headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (secret is not null)
        {
            request.Headers.TryAddWithoutValidation(WebhookSigning.SignatureHeader, WebhookSigning.Sign(secret, timestamp, body));
        }

        delivery.RequestHeaders = RecordableHeaders(request, callbackSecrets);

        // Safe to resend inside this attempt after a timeout or a 502: every try carries the same
        // X-Barako-Delivery id, and the Idempotency-Key when the runner supplied one, so a
        // receiver that already took the first one can tell the second is the same delivery.
        request.Options.Set(OutboundResilienceHandler.Replayable, true);
        OutboundResilienceHandler.SetTenant(request, tenant);

        return request;
    }

    /// <summary>
    /// The plaintext of the action's Secret, null when it has none, or the refusal when it cannot be read.
    /// </summary>
    private async Task<(string? Secret, WorkflowActionResult? Refusal)> UnprotectSecretAsync(
        Dictionary<string, string> parameters, string url, WebhookDelivery delivery, CancellationToken ct)
    {
        if (!WebhookSigning.HasSecret(parameters)) return (null, null);

        var stored = parameters[WebhookSigning.SecretParameter];
        var secret = _protector.Unprotect(stored);
        if (secret is not null) return (secret, null);

        // Refused rather than sent unsigned. A receiver that checks signatures would reject
        // it anyway, and one that does not would never learn that signing had silently
        // stopped.
        //
        // Two different reasons land here and an operator needs to know which. A value that
        // is not shaped like an envelope at all was saved before this Secret was ever
        // protected (a workflow from before #524, or a custom action from before #526) and no
        // key will ever decrypt it; recreating the workflow is the only fix. A value that is
        // shaped right but still will not decrypt is a rotated Secrets:Key, and the fix is to
        // enter the secret again.
        if (!WebhookSigning.CouldBeCiphertext(stored))
        {
            _logger.LogWarning("The webhook secret for {Url} is not protected. Skipping webhook action.", Redact(url));
            delivery.Error = "The secret is not protected. Recreate the workflow.";
            await RecordAsync(delivery, ct);
            return (null, WorkflowActionResult.PermanentFailure(
                $"The webhook secret for {Redact(url)} is not protected. Recreate the workflow."));
        }

        _logger.LogWarning("The webhook secret for {Url} could not be decrypted. Skipping webhook action.", Redact(url));
        delivery.Error = "The webhook secret could not be decrypted. Enter it again on the workflow.";
        await RecordAsync(delivery, ct);
        return (null, WorkflowActionResult.PermanentFailure(
            $"The webhook secret for {Redact(url)} could not be decrypted (Secrets:Key changed?). Enter it again on the workflow."));
    }

    /// <summary>
    /// The parameters with the connector's base URL and signing secret in place of <c>Url</c> and
    /// <c>Secret</c>, or the failure when the connector cannot be used.
    /// </summary>
    /// <remarks>
    /// Read through the run's own session, which is the run's tenant, so another tenant's connector is
    /// simply not found. The secret is put back as an <see cref="ISecretProtector"/> envelope so the
    /// address checks and signing below run the one path a typed Secret does. A missing connector
    /// fails the action before any request is built, and the message names the slug and no URL.
    /// </remarks>
    private async Task<(Dictionary<string, string>? Parameters, WorkflowActionResult? Refusal)> ResolveConnectorAsync(
        Dictionary<string, string> parameters, CancellationToken ct)
    {
        var slug = parameters[ConnectorParameter].Trim();

        if (!string.IsNullOrWhiteSpace(parameters.GetValueOrDefault("Url")) || WebhookSigning.HasSecret(parameters))
        {
            return (null, WorkflowActionResult.PermanentFailure(
                $"Webhook names connector '{slug}' and also a Url or Secret. Name the connector or the Url, not both."));
        }

        var connector = await _session.Query<Connector>().Live().FirstOrDefaultAsync(c => c.Slug == slug, ct);
        if (connector is null)
        {
            return (null, WorkflowActionResult.Failure($"Webhook names connector '{slug}', which does not exist."));
        }

        if (!connector.Enabled)
        {
            return (null, WorkflowActionResult.Failure($"Connector '{connector.Slug}' is disabled."));
        }

        var resolved = new Dictionary<string, string>(parameters) { ["Url"] = connector.BaseUrl };

        var stored = await _session.Query<ConnectorSecret>()
            .FirstOrDefaultAsync(x => x.ConnectorId == connector.Id && x.Key == ConnectorSecretKeys.SigningSecret, ct);
        if (stored is null) return (resolved, null);

        var plaintext = _connectorProtector?.Unprotect(stored.ProtectedValue);
        if (plaintext is null)
        {
            return (null, WorkflowActionResult.PermanentFailure(
                $"The signing secret of connector '{connector.Slug}' could not be decrypted under the current Connectors:Key. Enter it again on the connector."));
        }

        resolved[WebhookSigning.SecretParameter] = _protector.Protect(plaintext);
        return (resolved, null);
    }

    /// <summary>
    /// The content payload every webhook carries. An erased entry has no status, data or timestamps
    /// left to send, and the defaults of the object standing in for it would read as a move to Draft
    /// just now.
    /// </summary>
    /// <remarks>
    /// Serialised here rather than by JsonContent, because the signature is over the exact bytes on
    /// the wire and the receiver recomputes it over the exact bytes it read. A body serialised twice,
    /// once to sign and once to send, is only the same body by luck.
    /// </remarks>
    private async Task<byte[]> DefaultBodyAsync(
        barakoCMS.Models.Content content, string tenant, string? triggerEvent, CallbackHandoff? handoff, CancellationToken ct)
    {
        // The one place the address of a callback joins the body. Null when the step does not resume on a
        // callback, and a null field is left out, so the body is the one a step without ResumeOn has always sent.
        var callback = handoff is null ? null : new CallbackAddress(handoff.Url, handoff.Id);

        object payload = content is ErasedContent || triggerEvent == WorkflowEvents.Deleted
            ? new DeletedPayload(triggerEvent, tenant, content.Id, content.ContentType, callback)
            : new ContentPayload(
                triggerEvent, tenant, content.Id, content.ContentType, content.Status.ToString(),
                await DeliverableDataAsync(content, ct), content.CreatedAt, content.UpdatedAt, callback);

        return JsonSerializer.SerializeToUtf8Bytes(payload, PayloadJson);
    }

    /// <summary>The address a callback is posted to, as the body carries it. Secret.</summary>
    private sealed record CallbackAddress(string Url, string Id);

    private sealed record DeletedPayload(
        string? Event, string Tenant, Guid ContentId, string ContentType,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallbackAddress? Callback);

    private sealed record ContentPayload(
        string? Event, string Tenant, Guid ContentId, string ContentType, string Status,
        Dictionary<string, object> Data, DateTime CreatedAt, DateTime UpdatedAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallbackAddress? Callback);

    /// <summary>
    /// The row this delivery will leave behind, filled from what the runner put in the parameters.
    /// </summary>
    /// <remarks>
    /// The runner supplies <c>RunId</c>, <c>WorkflowId</c>, <c>TriggerEvent</c> and <c>Attempt</c>
    /// the same way it supplies <c>IdempotencyKey</c>. An action invoked some other way, such as a
    /// test, leaves them out and the row still gets written with what is known.
    /// </remarks>
    private static WebhookDelivery NewDelivery(IReadOnlyDictionary<string, string> parameters, string redactedUrl)
    {
        var delivery = new WebhookDelivery
        {
            Id = Guid.NewGuid(),
            Url = redactedUrl,
            Event = parameters.GetValueOrDefault("TriggerEvent") ?? string.Empty,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        if (Guid.TryParse(parameters.GetValueOrDefault("RunId"), out var runId)) delivery.RunId = runId;
        if (Guid.TryParse(parameters.GetValueOrDefault("WorkflowId"), out var workflowId)) delivery.WorkflowId = workflowId;
        if (int.TryParse(parameters.GetValueOrDefault("Attempt"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var attempt) && attempt > 0)
        {
            delivery.Attempt = attempt;
        }

        return delivery;
    }

    /// <summary>
    /// Every header on the request except the signature and any bearer token, and with the value of any
    /// that holds one of the <paramref name="secrets"/> replaced.
    /// </summary>
    private static Dictionary<string, string> RecordableHeaders(HttpRequestMessage request, IReadOnlyCollection<string>? secrets)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, values) in request.Headers)
        {
            if (string.Equals(name, WebhookSigning.SignatureHeader, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase)) continue;
            headers[name] = string.Join(", ", values);
        }

        if (request.Content is not null)
        {
            foreach (var (name, values) in request.Content.Headers)
            {
                headers[name] = string.Join(", ", values);
            }
        }

        if (secrets is null) return headers;

        foreach (var (name, value) in headers.ToList())
        {
            if (secrets.Any(secret => value.Contains(secret, StringComparison.Ordinal)))
            {
                headers[name] = ConnectorDeliveryRedaction.Marker;
            }
        }

        return headers;
    }

    private static void AddIdempotencyKey(HttpRequestMessage request, Dictionary<string, string> parameters, CallbackHandoff? handoff)
    {
        // The key the runner computed for this attempt, sent so the receiver can recognise a
        // duplicate. It is stable across retries of the same action, which is what makes a
        // retry safe to make: without the header the receiver has no way to tell a retry from a
        // second publish, and the retry policy's whole premise is that it can.
        //
        // The runner has always put this in the parameters and nothing read it. That made the
        // key dead: the retries happened, the header did not, and every comment claiming a
        // duplicate would be absorbed downstream was describing something that was not sent.
        if (parameters.TryGetValue("IdempotencyKey", out var idempotencyKey)
            && !string.IsNullOrWhiteSpace(idempotencyKey))
        {
            // A step that resumes on a callback sends a new address each time it is minted afresh, so the
            // key carries a digest of that address's hash. A receiver that dedupes on the key then sees a
            // new key with the new address, and not the old key bound to a voided one.
            request.Headers.TryAddWithoutValidation(
                "Idempotency-Key", handoff is null ? idempotencyKey : CallbackAttempts.KeyFor(idempotencyKey, handoff));
        }
    }

    /// <summary>
    /// Reads the response body under its own deadline. The client's timeout ends at the headers, so
    /// a receiver that sends them and then drips the body would hold this run until its lease
    /// lapsed. Returns the failure to hand back when the body did not arrive in time, else null.
    /// </summary>
    private async Task<WorkflowActionResult?> ReadBodyWithinAllowanceAsync(
        HttpResponseMessage response, WebhookDelivery delivery, string url, IReadOnlyCollection<string>? secrets,
        Stopwatch timer, CancellationToken ct)
    {
        using var allowance = CancellationTokenSource.CreateLinkedTokenSource(ct);
        allowance.CancelAfter(BodyTimeout);
        try
        {
            delivery.ResponseBody = secrets is null
                ? await ReadBoundedAsync(response.Content, allowance.Token)
                : await ConnectorDeliveryRedaction.ReadBodyAsync(response.Content, secrets, allowance.Token);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timer.Stop();
            _logger.LogWarning("Webhook to {Url} answered {StatusCode} but its body did not arrive in time", Redact(url), response.StatusCode);

            delivery.DurationMs = timer.ElapsedMilliseconds;
            delivery.Error = "The response body did not arrive in time.";
            await RecordAsync(delivery, ct);

            return WorkflowActionResult.Failure(
                $"Webhook to {Redact(url)} answered {(int)response.StatusCode} but its response body did not arrive in time.")
                with { ResponseStatus = (int)response.StatusCode };
        }
    }

    /// <summary>The first <see cref="WebhookDelivery.ResponseBodyLimit"/> bytes of the body, or null when there were none.</summary>
    private static async Task<string?> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);

        var buffer = new byte[WebhookDelivery.ResponseBodyLimit];
        var total = 0;

        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0) break;
            total += read;
        }

        return total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total);
    }

    /// <summary>
    /// Writes the row. A failure to record is logged and does not change the outcome: the delivery
    /// happened or did not, and the row is the record of that rather than part of it.
    /// </summary>
    private async Task RecordAsync(WebhookDelivery delivery, CancellationToken ct)
    {
        try
        {
            _session.Store(delivery);
            await _session.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Could not record webhook delivery {DeliveryId} ({Exception})",
                delivery.Id, ex.GetType().Name);
        }
    }

    /// <summary>
    /// The content data a webhook may carry: the fields the content type marks Public, and nothing
    /// at all from a document that is itself Sensitive or Hidden.
    /// </summary>
    /// <remarks>
    /// A webhook target is an arbitrary URL and there is no user behind a workflow, so there are no
    /// roles to mask against and the anonymous delivery projection is the right one. The field
    /// allowlist comes from <see cref="PublicDelivery.PublicData"/>, the same function the public
    /// read path uses, because a second copy of the rules is a second thing to keep in step.
    ///
    /// A missing content type definition yields nothing rather than everything: with no schema to
    /// say which fields are Public, there is no basis for sending any of them.
    ///
    /// Note that <c>IsPubliclyDeliverable</c> is deliberately not consulted. That flag governs the
    /// anonymous HTTP surface, and a webhook is configured by an operator rather than requested by
    /// the public; the sensitivity rules are what a webhook has to respect.
    /// </remarks>
    private async Task<Dictionary<string, object>> DeliverableDataAsync(barakoCMS.Models.Content content, CancellationToken ct)
    {
        if (content.Sensitivity != SensitivityLevel.Public)
            return new Dictionary<string, object>();

        var definition = await _session.Query<ContentTypeDefinition>()
            .FirstNamedAsync(content.ContentType, ct);

        // A file field holds the id of a file the receiver may not be allowed to read, and a
        // workflow has no caller to ask the file store as, so it is left out as delivery leaves out
        // a file it may not show.
        return PublicFileFields.LeaveOut(PublicDelivery.PublicData(content, definition), definition);
    }

    private async Task<bool> IsUrlSafeAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;

        // A scratch tenant's name is not looked up, because the lookup leaves the process and the capture answers the request.
        // Everything the guard decides without a lookup still applies, so an address in a blocked range and localhost fail
        // the step as they do for a real tenant. What a name resolves to is not checked in a test run.
        if (ScratchTenants.IsScratch(TenantScopes.SlugFor(_session.TenantId)))
        {
            return _addressGuard.IsHostAllowedWithoutLookup(uri.Host, uri.Port);
        }

        return await _addressGuard.IsHostAllowedAsync(uri.Host, uri.Port, ct);
    }

    /// <summary>
    /// Sends the request. For a scratch tenant the capture is marked for the tenant's own slug here, so the request is
    /// captured whether or not the work that called this carried the run's mark.
    /// </summary>
    /// <remarks>
    /// Not async: the mark is read where the request enters the handlers, in the part of the call that runs before its
    /// first await, and what runs after that carries the context it was started under. Putting the mark back as the
    /// call returns leaves the caller's own context as it was.
    /// </remarks>
    private static Task<HttpResponseMessage> SendCapturedAsync(HttpClient client, HttpRequestMessage request, string tenant, CancellationToken ct)
    {
        using var armed = barakoCMS.Infrastructure.Capture.ScratchRunMark.Arm(tenant);
        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }
    /// <summary>
    /// The part of a webhook URL that is safe to write down.
    /// </summary>
    /// <remarks>
    /// Scheme, host and port only. The userinfo, path and query string are all dropped, because a
    /// webhook URL routinely carries a secret in any of them, and the path is where the three most
    /// common webhook providers put theirs: a Discord URL is
    /// <c>https://discord.com/api/webhooks/{id}/{token}</c>, Slack's is
    /// <c>https://hooks.slack.com/services/{a}/{b}/{secret}</c>, and Teams' incoming webhook key is
    /// likewise in the path. Keeping the path on the theory that userinfo and query are "how most
    /// providers authenticate" was true of some providers and not of these three, and is the gap
    /// this method used to have.
    ///
    /// This matters more than a log line usually would. The error text is persisted on the run and
    /// returned by the workflow-run API, so an unredacted URL puts a live credential in the database,
    /// in the API response, and in whatever aggregates the logs, readable by everybody who can view
    /// runs rather than only by the person who configured it.
    ///
    /// The host is kept deliberately. "A webhook failed" with nothing else is not diagnosable, but
    /// the operator already knows which webhook they configured, and the connector or definition
    /// name travels in the same log line or failure message, so the host is enough to tell one
    /// integration from another without keeping a path that might be the credential itself.
    /// </remarks>
    internal static string Redact(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            // Unparseable, so nothing can be said about which part is the secret. The configured
            // value is refused earlier for exactly this, so reaching here means something else.
            return "(the configured URL could not be parsed)";
        }

        // GetLeftPart(Authority) stops before the path, so userinfo, path and query are all gone in
        // one call. UserName and Password still have to be cleared on the builder first: an
        // unbuilt UriBuilder around a URL with credentials in it renders them back into the
        // authority string otherwise.
        var builder = new UriBuilder(parsed) { UserName = string.Empty, Password = string.Empty };

        return builder.Uri.GetLeftPart(UriPartial.Authority);
    }
}
