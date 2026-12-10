namespace barakoCMS.Features.Workflows;

/// <summary>The bounds on a <c>Wait</c> step: how long it may wait, and how many runs a tenant may have waiting.</summary>
/// <remarks>
/// Named here so the save-time check, the park-time check and the documentation read one number.
/// A wait with no end, or a tenant with a million parked runs, is a table that only grows.
/// </remarks>
internal static class WorkflowWaitLimits
{
    /// <summary>The longest a step may wait. A save naming more is refused.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromDays(30);

    /// <summary>The shortest a step may wait.</summary>
    public static readonly TimeSpan MinTimeout = TimeSpan.FromMinutes(1);

    /// <summary>How many runs one tenant may have parked, when nothing is set.</summary>
    public const int DefaultMaxWaitingRuns = 1000;

    /// <summary>The setting for how many runs one tenant may have parked.</summary>
    public const string MaxWaitingRunsKey = "Workflows:MaxWaitingRuns";

    /// <summary>
    /// The most parked runs one signal reads at a time, and for a trigger that reads the truth the most it
    /// resumes itself. The rest are marked due for the runner, so a signal from the projection daemon does
    /// a bounded amount of work however many runs wait on one key.
    /// </summary>
    public const int MaxSignalFanOut = 50;

    /// <summary>What a step that would pass the bound is told.</summary>
    public static string AtTheBound(int limit) =>
        $"This tenant already has {limit} runs waiting, the most it may have, so this step did not wait.";

    /// <summary>The setting, or the default when it is missing or not between 1 and 100000.</summary>
    public static int MaxWaitingRuns(Microsoft.Extensions.Configuration.IConfiguration? config)
    {
        var set = config?.GetValue<int?>(MaxWaitingRunsKey);
        return set is > 0 and <= 100_000 ? set.Value : DefaultMaxWaitingRuns;
    }

    /// <summary>
    /// Reads a timeout such as <c>30m</c>, <c>24h</c> or <c>7d</c>: a whole number and a unit, between
    /// <see cref="MinTimeout"/> and <see cref="MaxTimeout"/>.
    /// </summary>
    /// <param name="problem">What is wrong with it, when it is refused. Names the bound and never echoes the text.</param>
    public static bool TryParseTimeout(string? text, out TimeSpan timeout, out string? problem)
    {
        timeout = default;
        problem = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            problem = "Timeout is required. Write a whole number and m, h or d, such as 30m, 24h or 7d.";
            return false;
        }

        if (!ScheduleOffset.TryParse(text.Trim(), out var parsed) || text.Trim()[0] is '+' or '-')
        {
            problem = "Timeout must be a whole number and m, h or d, such as 30m, 24h or 7d.";
            return false;
        }

        if (parsed < MinTimeout)
        {
            problem = $"Timeout must be at least {Describe(MinTimeout)}.";
            return false;
        }

        if (parsed > MaxTimeout)
        {
            problem = $"Timeout may be at most {Describe(MaxTimeout)}, the longest a step waits.";
            return false;
        }

        timeout = parsed;
        return true;
    }

    private static string Describe(TimeSpan span) =>
        span.TotalDays >= 1 ? $"{span.TotalDays:0}d" : span.TotalHours >= 1 ? $"{span.TotalHours:0}h" : $"{span.TotalMinutes:0}m";
}
