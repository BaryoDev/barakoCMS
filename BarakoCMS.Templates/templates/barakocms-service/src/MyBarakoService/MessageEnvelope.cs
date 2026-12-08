using System.Text.Json;

namespace MyBarakoService;

/// <summary>
/// What a <c>Publish</c> step sends: the message id, the type, the tenant and the payload the step
/// named. The payload holds text values only, so a number is parsed here.
/// </summary>
public sealed record MessageEnvelope(
    Guid MessageId,
    string Topic,
    string MessageType,
    string Tenant,
    DateTimeOffset CreatedAt,
    Dictionary<string, string> Payload)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Null when the body is not a message this service understands.</summary>
    public static MessageEnvelope? Parse(ReadOnlySpan<byte> body)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<MessageEnvelope>(body, Json);
            return envelope is not null && envelope.MessageId != Guid.Empty
                   && !string.IsNullOrWhiteSpace(envelope.MessageType) && envelope.Payload is not null
                ? envelope
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
