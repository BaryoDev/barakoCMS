namespace barakoCMS.Features.Config.Test;

/// <summary>
/// The bounds of <c>POST /api/config/test</c>, read from <c>Config:Tests</c>. A value out of range stops the host at
/// start instead of being clamped, and the defaults add the route and change nothing that exists.
/// </summary>
/// <param name="Enabled">Whether the route answers. False answers 404 and nothing else changes.</param>
/// <param name="MaxCasesPerRun">The most cases one call runs.</param>
/// <param name="MaxActionsPerCase">The most action attempts the drain of one case makes before the case ends as truncated.</param>
/// <param name="CaseTimeout">The longest one case may take.</param>
/// <param name="RequireOnApply">Whether an apply or a package install runs the cases first and is refused when one fails, for a call that does not say.</param>
internal sealed record ConfigTestRouteOptions(
    bool Enabled, int MaxCasesPerRun, int MaxActionsPerCase, TimeSpan CaseTimeout, bool RequireOnApply = false)
{
    public const string EnabledKey = "Config:Tests:Enabled";
    public const string MaxCasesPerRunKey = "Config:Tests:MaxCasesPerRun";
    public const string MaxActionsPerCaseKey = "Config:Tests:MaxActionsPerCase";
    public const string CaseTimeoutSecondsKey = "Config:Tests:CaseTimeoutSeconds";
    public const string RequireOnApplyKey = "Config:Tests:RequireOnApply";

    public const int DefaultMaxCasesPerRun = 25;
    public const int CeilingMaxCasesPerRun = 100;
    public const int DefaultMaxActionsPerCase = 50;
    public const int CeilingMaxActionsPerCase = 500;
    public const int DefaultCaseTimeoutSeconds = 20;
    public const int CeilingCaseTimeoutSeconds = 120;

    /// <summary>The most a candidate document may be, as JSON in UTF-8. The size a solution package is held to.</summary>
    public const int MaxDocumentBytes = 2 * 1024 * 1024;

    public static ConfigTestRouteOptions From(IConfiguration configuration) => new(
        configuration.GetValue(EnabledKey, true),
        InRange(MaxCasesPerRunKey, configuration.GetValue(MaxCasesPerRunKey, DefaultMaxCasesPerRun), CeilingMaxCasesPerRun),
        InRange(MaxActionsPerCaseKey, configuration.GetValue(MaxActionsPerCaseKey, DefaultMaxActionsPerCase), CeilingMaxActionsPerCase),
        TimeSpan.FromSeconds(InRange(
            CaseTimeoutSecondsKey, configuration.GetValue(CaseTimeoutSecondsKey, DefaultCaseTimeoutSeconds), CeilingCaseTimeoutSeconds)),
        configuration.GetValue(RequireOnApplyKey, false));

    private static int InRange(string key, int value, int ceiling) =>
        value >= 1 && value <= ceiling
            ? value
            : throw new InvalidOperationException($"{key} is {value}, and it has to be a whole number from 1 to {ceiling}.");
}
