namespace BarakoCMS.Service.Conformance;

/// <summary>What the pack needs to know about the service it is checking.</summary>
public sealed class ConformanceOptions
{
    /// <summary>The route the service receives deliveries on, relative to the client's base address.</summary>
    public string Path { get; init; } = "/messages";

    /// <summary>The secret the service verifies signatures with. A test value, never a production one.</summary>
    public required string Secret { get; init; }

    /// <summary>The tenant the service answers for. A delivery naming another tenant must be refused.</summary>
    public string Tenant { get; init; } = "default";

    /// <summary>The message type the service handles, as the <c>MessageType</c> of a Publish step.</summary>
    public required string MessageType { get; init; }

    /// <summary>
    /// A payload the service's handler accepts and writes a result for. Text values only, as a Publish
    /// step sends them. It needs at least one value with a letter or a digit in it.
    /// </summary>
    public Dictionary<string, string> Payload { get; init; } = new();

    /// <summary>The fake barakoCMS the service writes its result to. Point the service's barakoCMS URL at it.</summary>
    public required FakeBarako Sink { get; init; }

    /// <summary>The clock window the service accepts a timestamp in, either way. 300 seconds is what docs/webhooks.md uses.</summary>
    public TimeSpan Tolerance { get; init; } = TimeSpan.FromSeconds(300);

    /// <summary>
    /// How long barakoCMS waits for one attempt (<c>Workflows:Outbound:AttemptTimeoutSeconds</c>, 10 seconds by
    /// default). A service has to answer inside it, with a retryable status when its write is slow.
    /// </summary>
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The size of the body the oversized-body check sends, in bytes, and so the size the service has to
    /// refuse. The default is one byte over 64 KB. Null skips the check.
    /// </summary>
    public int? OversizeBytes { get; init; } = DefaultOversizeBytes;

    /// <summary>The clock timestamps are taken from. A service running on a fake clock needs the same one here.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Check ids to skip, each with the reason. A skipped check is reported as skipped, never as passed.</summary>
    public Dictionary<string, string> Skip { get; init; } = new();

    /// <summary>One byte over 64 KB.</summary>
    public const int DefaultOversizeBytes = 64 * 1024 + 1;
}
