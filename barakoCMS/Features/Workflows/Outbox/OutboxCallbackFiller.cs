using System.Text.Json;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;

namespace barakoCMS.Features.Workflows.Outbox;

/// <summary>
/// Gives a message its one-time callback address at the moment it is sent, and at no other time.
/// </summary>
/// <remarks>
/// A message of a Publish step that resumes on a callback stores <see cref="OutboxCallback"/> and a body
/// with stand-ins where the address and the id go. This derives the id again from the key ring, checks it
/// against the stored hash, and returns a copy of the message with the stand-ins filled in. The copy is
/// what is signed and sent. The stored message is never changed, so the id is in memory for the one send
/// and in no row, no delivery record, no log line and no error text. Every send of one message derives
/// the same id from the same inputs, so a redelivery sends the same bytes.
/// </remarks>
internal sealed class OutboxCallbackFiller(ISecretProtector? protector)
{
    /// <summary>The message to send, or why it is not to be sent. A refusal names no key and no id.</summary>
    internal readonly record struct Filled(OutboxMessage? Message, string? Refusal);

    public Filled Fill(OutboxMessage message, DateTimeOffset now)
    {
        if (message.Callback is not { } callback)
        {
            return new Filled(message, null);
        }

        if (Malformed(callback))
        {
            return Refuse("The callback reference of this message is incomplete, so no address could be made for it.");
        }

        if (callback.ExpiresAt <= now)
        {
            return Refuse("The callback address of this message expired before it was sent.");
        }

        if ((protector as IKeyRingProtector)?.Ring is not { } ring || message.RunId is not { } runId)
        {
            return Refuse("The callback address of this message could not be derived here.");
        }

        var id = CallbackIds.Derive(ring, message.Tenant, runId, callback.Ordinal, callback.Nonce)
            .FirstOrDefault(derived => CallbackIds.SameHash(callback.Hash, CallbackIds.Hash(derived)));

        if (id is null)
        {
            return Refuse("The callback address of this message could not be derived under any configured key.");
        }

        return new Filled(Copy(message, Replace(message.Body, callback, id)), null);
    }

    /// <summary>
    /// A reference that cannot be filled: a stand-in missing, empty or shared by both holes, or no route,
    /// nonce or hash. <see cref="OutboxCallback"/> is a public type, so a reference may be built by hand.
    /// </summary>
    private static bool Malformed(OutboxCallback callback) =>
        string.IsNullOrWhiteSpace(callback.UrlHole)
        || string.IsNullOrWhiteSpace(callback.IdHole)
        || string.Equals(callback.UrlHole, callback.IdHole, StringComparison.Ordinal)
        || string.IsNullOrWhiteSpace(callback.Route)
        || string.IsNullOrWhiteSpace(callback.Nonce)
        || string.IsNullOrWhiteSpace(callback.Hash);

    private static Filled Refuse(string reason) => new(null, reason);

    private static string Replace(string body, OutboxCallback callback, string id) =>
        body
            .Replace(callback.UrlHole, Escaped($"{callback.Route.TrimEnd('/')}/{id}"), StringComparison.Ordinal)
            .Replace(callback.IdHole, Escaped(id), StringComparison.Ordinal);

    // The text as the serializer that wrote the body escapes it, so the filled body is the body that
    // serializing the real values would have produced.
    private static string Escaped(string text) => JsonEncodedText.Encode(text).ToString();

    /// <summary>A message that is not the tracked one, so that nothing sent from it is saved back.</summary>
    private static OutboxMessage Copy(OutboxMessage message, string body) => new()
    {
        Id = message.Id,
        Tenant = message.Tenant,
        RunId = message.RunId,
        WorkflowId = message.WorkflowId,
        ContentType = message.ContentType,
        ContentId = message.ContentId,
        Topic = message.Topic,
        MessageType = message.MessageType,
        Url = message.Url,
        Secret = message.Secret,
        Body = body,
        CreatedAt = message.CreatedAt,
        Status = message.Status,
        Attempts = message.Attempts,
        NextAttemptAt = message.NextAttemptAt,
        LeasedUntil = message.LeasedUntil,
        DeliveredAt = message.DeliveredAt,
        LastError = message.LastError,
    };
}
