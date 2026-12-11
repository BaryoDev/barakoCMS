namespace barakoCMS.Features.Config.TestCases;

/// <summary>
/// The bounds on stored test cases, read from <c>Config:Tests</c>. The defaults leave a document
/// without cases untouched, and a value out of range stops the host at start instead of being
/// clamped.
/// </summary>
/// <param name="MaxCasesStored">The most cases a tenant holds, checked when a document is planned.</param>
/// <param name="MaxEntriesPerCase">The most entries one case gives.</param>
internal sealed record ConfigTestOptions(int MaxCasesStored, int MaxEntriesPerCase)
{
    public const string MaxCasesStoredKey = "Config:Tests:MaxCasesStored";
    public const string MaxEntriesPerCaseKey = "Config:Tests:MaxEntriesPerCase";

    public const int DefaultMaxCasesStored = 200;
    public const int CeilingMaxCasesStored = 1000;
    public const int DefaultMaxEntriesPerCase = 20;
    public const int CeilingMaxEntriesPerCase = 100;

    /// <summary>The most one case may be, as JSON in UTF-8.</summary>
    public const int MaxCaseBytes = 64 * 1024;

    /// <summary>The longest key, the same shape as a request slug.</summary>
    public const int MaxKeyLength = 60;

    public static ConfigTestOptions From(IConfiguration configuration) => new(
        InRange(MaxCasesStoredKey, configuration.GetValue("Config:Tests:MaxCasesStored", DefaultMaxCasesStored), CeilingMaxCasesStored),
        InRange(MaxEntriesPerCaseKey, configuration.GetValue("Config:Tests:MaxEntriesPerCase", DefaultMaxEntriesPerCase), CeilingMaxEntriesPerCase));

    private static int InRange(string key, int value, int ceiling) =>
        value >= 1 && value <= ceiling
            ? value
            : throw new InvalidOperationException($"{key} is {value}, and it has to be a whole number from 1 to {ceiling}.");
}

/// <summary>Refuses to start a host whose test case or test route bounds are out of range.</summary>
internal sealed class ConfigTestOptionsCheck(IConfiguration configuration) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = ConfigTestOptions.From(configuration);
        _ = Test.ConfigTestRouteOptions.From(configuration);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
