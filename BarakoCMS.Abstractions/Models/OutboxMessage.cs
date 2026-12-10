namespace barakoCMS.Models;

/// <summary>Where an <see cref="OutboxMessage"/> is in its delivery.</summary>
public enum OutboxStatus
{
    /// <summary>Waiting to be sent, or waiting for its next attempt.</summary>
    Pending = 0,

    /// <summary>The receiver answered with a success status.</summary>
    Delivered = 1,

    /// <summary>Given up on: a refusal that a retry cannot change, or the attempts ran out.</summary>
    DeadLettered = 2,
}

/// <summary>
/// A message a workflow's Publish action left for an outside service, kept until it is delivered.
/// </summary>
/// <remarks>
/// Written in the same transaction that records the action as succeeded, or as parked for a callback, so
/// the run says "published" only when this row exists, and a run that is rolled back leaves no message behind. A sender sends
/// it afterwards and retries with backoff, so an outage on the receiving side delays the message and
/// does not lose it. <see cref="Id"/> is sent as the message id and is stable across retries, which
/// is what lets a receiver drop a duplicate.
/// </remarks>
public class OutboxMessage
{
    /// <summary>The message id, and the receiver's dedupe key.</summary>
    public Guid Id { get; set; }

    public string Tenant { get; set; } = string.Empty;

    public Guid? RunId { get; set; }

    public Guid? WorkflowId { get; set; }

    public string ContentType { get; set; } = string.Empty;

    public Guid ContentId { get; set; }

    public string Topic { get; set; } = string.Empty;

    public string MessageType { get; set; } = string.Empty;

    /// <summary>Where it goes. Read only by the sender; never served over the API.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>The signing secret as the workflow stores it, encrypted. Null sends unsigned.</summary>
    public string? Secret { get; set; }

    /// <summary>The exact JSON that is sent and signed.</summary>
    public string Body { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public OutboxStatus Status { get; set; } = OutboxStatus.Pending;

    /// <summary>How many sends have been tried.</summary>
    public int Attempts { get; set; }

    /// <summary>The earliest the next send may start.</summary>
    public DateTimeOffset NextAttemptAt { get; set; }

    /// <summary>Held by a sender until then, so two nodes do not send the same message.</summary>
    public DateTimeOffset? LeasedUntil { get; set; }

    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>Why the last send failed. Never a response body.</summary>
    public string? LastError { get; set; }

    /// <summary>
    /// Set when the Publish step that queued this message resumes on a callback. It names the address
    /// the sender builds, and holds nothing that opens it. Null on every other message, and on every
    /// message stored before it existed.
    /// </summary>
    public OutboxCallback? Callback { get; set; }
}

/// <summary>
/// What the sender needs to give a message its one-time callback address, and nothing that opens it.
/// </summary>
/// <remarks>
/// The id of the address is not stored, here or anywhere. The sender derives it at send time from the
/// deployment's key ring, the tenant, the run, the step and <see cref="Nonce"/>, and checks the result
/// against <see cref="Hash"/>. The <see cref="OutboxMessage.Body"/> of the message holds <see cref="UrlHole"/> and
/// <see cref="IdHole"/> where the address and the id go, so what is stored is the same for every send
/// and what is signed and sent is filled in on the way out.
/// </remarks>
public class OutboxCallback
{
    /// <summary>The random part of the derivation, in base64url. Not a secret: it opens nothing without the key.</summary>
    public string Nonce { get; set; } = string.Empty;

    /// <summary>The SHA-256 of the id in lower case hex, the same text the run's wait is keyed by.</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>The position of the step in its run, which is part of the derivation.</summary>
    public int Ordinal { get; set; }

    /// <summary>When the address stops working. A message not sent by then is not sent.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The address up to the id, without a trailing slash. The id is added after one.</summary>
    public string Route { get; set; } = string.Empty;

    /// <summary>The text in <see cref="OutboxMessage.Body"/> that stands for the whole address.</summary>
    public string UrlHole { get; set; } = string.Empty;

    /// <summary>The text in <see cref="OutboxMessage.Body"/> that stands for the id.</summary>
    public string IdHole { get; set; } = string.Empty;
}
