namespace BarakoCMS.Service.Conformance;

/// <summary>How barakoCMS reads a reply to a delivery.</summary>
internal enum Answer
{
    /// <summary>2xx: the message is delivered.</summary>
    Accepted,

    /// <summary>4xx except 408, 425 and 429: the message is wrong and is never sent again.</summary>
    Refused,

    /// <summary>5xx, 408, 425 and 429: sent again later, with the same message id.</summary>
    Retryable,

    /// <summary>Anything else, such as a redirect.</summary>
    Other,

    /// <summary>No reply came, within the attempt timeout or at all. barakoCMS treats it as retryable.</summary>
    None,
}

/// <summary>What the service answered to one delivery, and what was sent.</summary>
internal sealed record Reply(Answer Kind, int? Status, string Sent, string? Error)
{
    public static Answer Classify(int status) => status switch
    {
        >= 200 and < 300 => Answer.Accepted,
        408 or 425 or 429 => Answer.Retryable,
        >= 400 and < 500 => Answer.Refused,
        >= 500 => Answer.Retryable,
        _ => Answer.Other,
    };

    /// <summary>For a failure message: what was sent and what came back.</summary>
    public string Describe() => Status is { } status ? $"{Sent} was answered {status}" : $"{Sent} got no answer ({Error})";
}
