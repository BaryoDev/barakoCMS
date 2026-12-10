namespace BarakoCMS.Service.Conformance;

/// <summary>One rule a service has to keep. A check never throws for a service's fault: it says what the service did.</summary>
internal abstract class Check
{
    /// <summary>The name in the report. Kebab case, and the same forever: a service skips a check by it.</summary>
    public abstract string Id { get; }

    /// <summary>Why this check cannot run with these options, or null when it can.</summary>
    public virtual string? SkipReason(ConformanceOptions options) => null;

    /// <summary>Null when the service kept the rule, else what it did wrong, with the request and the status seen.</summary>
    public abstract Task<string?> RunAsync(Run run);
}

internal static class CheckList
{
    public static IReadOnlyList<Check> All { get; } =
    [
        new ValidDeliveryAccepted(),
        new RawBodyIsVerified(),
        new BadSignatureRefused(),
        new TamperedBodyRefused(),
        new MissingHeaderRefused(),
        new StaleTimestampRefused(),
        new FutureTimestampRefused(),
        new InsideWindowAccepted(),
        new WrongTenantRefused(),
        new DuplicateHandledOnce(),
        new ConcurrentCopyNotLost(),
        new RetryAfterFailureHandled(),
        new SlowWriteAnswersInTime(),
        new WriteCarriesIdempotencyKey(),
        new OversizedBodyRefused(),
    ];
}
