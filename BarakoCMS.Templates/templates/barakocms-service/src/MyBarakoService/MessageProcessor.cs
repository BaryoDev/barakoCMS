using Microsoft.Extensions.Options;

namespace MyBarakoService;

public enum Outcome
{
    /// <summary>Handled, and the result is written.</summary>
    Handled,

    /// <summary>The message id was seen already. Nothing ran, and the answer is a success so barakoCMS stops retrying.</summary>
    Duplicate,

    /// <summary>Headers missing, signature wrong, or timestamp outside the window.</summary>
    Unauthorized,

    /// <summary>A verified message that names another tenant than this service answers for.</summary>
    WrongTenant,

    /// <summary>The body is not a message, its type is not handled here, or its payload cannot be computed.</summary>
    BadMessage,

    /// <summary>
    /// Another copy of this message is being handled now. Answered with a status barakoCMS retries,
    /// because the first copy can still fail and the result would be lost if this one counted as done.
    /// </summary>
    InFlight,

    /// <summary>The write back failed, or there is no API key to write with. barakoCMS retries the delivery.</summary>
    Failed,
}

/// <summary>Verify, drop a repeat, handle, in that order.</summary>
public sealed class MessageProcessor(
    IOptions<ServiceOptions> options,
    PayComputeHandler handler,
    SeenMessages seen,
    TimeProvider clock,
    ILogger<MessageProcessor> log)
{
    public async Task<Outcome> ProcessAsync(string? timestamp, string? signature, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var o = options.Value;

        var check = DeliveryVerifier.Verify(
            o.Secret!, timestamp, signature, body.Span, clock.GetUtcNow(), TimeSpan.FromSeconds(o.ToleranceSeconds));
        if (check != DeliveryCheck.Ok)
        {
            log.LogWarning("Refused a delivery: {Check}", check);
            return Outcome.Unauthorized;
        }

        // Answered after the signature check so an unsigned caller learns nothing about the setup.
        if (string.IsNullOrWhiteSpace(o.ApiKey))
        {
            log.LogError("BarakoService:ApiKey is not set, so a result cannot be written. The delivery will be retried.");
            return Outcome.Failed;
        }

        var message = MessageEnvelope.Parse(body.Span);
        if (message is null) return Outcome.BadMessage;

        // The signature proves the body came from barakoCMS, not which tenant it was meant for.
        if (!string.Equals(message.Tenant, o.Tenant, StringComparison.Ordinal))
        {
            log.LogWarning("Refused message {MessageId}: it names another tenant", message.MessageId);
            return Outcome.WrongTenant;
        }

        if (message.MessageType != PayComputeHandler.MessageType)
        {
            log.LogWarning("Refused message {MessageId}: no handler for type {MessageType}", message.MessageId, message.MessageType);
            return Outcome.BadMessage;
        }

        return await HandleOnceAsync(message, o, ct);
    }

    /// <summary>Runs the handler for an id not seen before, and records how it ended.</summary>
    private async Task<Outcome> HandleOnceAsync(MessageEnvelope message, ServiceOptions o, CancellationToken ct)
    {
        switch (seen.TryBegin(message.MessageId))
        {
            case BeginResult.Seen:
                log.LogInformation("Dropped message {MessageId}: already handled", message.MessageId);
                return Outcome.Duplicate;
            case BeginResult.InFlight:
                log.LogInformation("Message {MessageId}: another copy is being handled, asking barakoCMS to retry", message.MessageId);
                return Outcome.InFlight;
            case BeginResult.Full:
                log.LogError("Message {MessageId}: too many messages are being handled at once", message.MessageId);
                return Outcome.Failed;
        }

        // The id is released unless Complete ran, whatever way this block ends, so no exception can
        // leave it stuck as "being handled" and turn every retry into a silent drop.
        var finished = false;
        try
        {
            await handler.HandleAsync(message, o.ResultContentType, ct);
            seen.Complete(message.MessageId);
            finished = true;
            return Outcome.Handled;
        }
        catch (Exception ex) when (ex is InvalidMessageException or OverflowException or FormatException)
        {
            // Remembered: the message will never be right, and a copy of it is dropped as a repeat.
            seen.Complete(message.MessageId);
            finished = true;
            log.LogWarning("Message {MessageId} cannot be computed: {Reason}", message.MessageId, ex.Message);
            return Outcome.BadMessage;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            log.LogError("Message {MessageId}: the write back failed ({Error})", message.MessageId, ex.GetType().Name);
            return Outcome.Failed;
        }
        finally
        {
            if (!finished) seen.Abandon(message.MessageId);
        }
    }
}
