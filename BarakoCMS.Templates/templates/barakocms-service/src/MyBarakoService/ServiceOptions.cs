namespace MyBarakoService;

/// <summary>Read from the <c>BarakoService</c> section: appsettings, or environment variables named <c>BarakoService__Secret</c> and so on.</summary>
public sealed class ServiceOptions
{
    public const string Section = "BarakoService";

    /// <summary>
    /// The secret the Publish step signs with. Set it in the environment, never in a file that is
    /// committed. There is no default, and the service refuses to start without one.
    /// </summary>
    public string? Secret { get; set; }

    /// <summary>Where barakoCMS answers, for example <c>http://app:8080</c>.</summary>
    public string? BarakoUrl { get; set; }

    /// <summary>
    /// An API key (a <c>bcms_</c> value) scoped to creating the one result content type. Sent as a
    /// bearer token. Set it in the environment, like the secret.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>How far a delivery's timestamp may be from now, in seconds, either way.</summary>
    public int ToleranceSeconds { get; set; } = 300;

    /// <summary>
    /// The tenant this service answers for, required: <c>default</c> for a site with one tenant. A
    /// message naming another tenant, or none, is refused after its signature verifies
    /// (docs/webhooks.md, "One receiver, several tenants"). The signature proves a body came from
    /// barakoCMS, not which tenant it was for, and a holder of the secret can sign any tenant.
    /// </summary>
    public string? Tenant { get; set; }

    /// <summary>The content type a result is written to. Create it in barakoCMS before the first message.</summary>
    public string ResultContentType { get; set; } = "payResult";

    /// <summary>How long a handled message id is remembered, in hours.</summary>
    public int RememberHours { get; set; } = 24;

    /// <summary>The most message ids held at once. At the cap the oldest finished id is forgotten.</summary>
    public int MaxRememberedMessages { get; set; } = 100_000;

    /// <summary>
    /// The largest body accepted, in bytes. A larger one is answered 413, which barakoCMS does not retry.
    /// </summary>
    public int MaxBodyBytes { get; set; } = 64 * 1024;

    /// <summary>
    /// How long the write back may take, in seconds. Keep it under barakoCMS's attempt timeout
    /// (<c>Workflows:Outbound:AttemptTimeoutSeconds</c>, 10 by default), so a copy that barakoCMS gave up
    /// on has finished by the time it sends the next one.
    /// </summary>
    public int WriteTimeoutSeconds { get; set; } = 8;
}
