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

    /// <summary>How many runs one tenant may have polling, when nothing is set. They count in the runs waiting too.</summary>
    public const int DefaultMaxPollingRuns = 20;

    /// <summary>The setting for how many runs one tenant may have parked on a wait that polls.</summary>
    public const string MaxPollingRunsKey = "Workflows:MaxPollingRuns";

    /// <summary>The shortest time between two polls of a wait.</summary>
    public static readonly TimeSpan MinPollInterval = TimeSpan.FromMinutes(1);

    /// <summary>The longest time between two polls of a wait.</summary>
    public static readonly TimeSpan MaxPollInterval = TimeSpan.FromHours(24);

    /// <summary>The most polls one wait makes before its deadline, which makes one more.</summary>
    public const int MaxPollsPerWait = 500;

    /// <summary>How many polls in a row may be bad before the step fails. A refused credential fails it at the first.</summary>
    public const int MaxBadPollsInARow = 3;

    /// <summary>
    /// The most time one poll has, the answer read included. A poll that runs longer is a bad one, so a service
    /// that hangs holds a runner for this long and no longer.
    /// </summary>
    public static readonly TimeSpan PollTimeLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long the one request of a poll waits for the answer to start. Under <see cref="PollTimeLimit"/>, so
    /// the request ends as a timeout of its own, which the outbound breaker counts, before the poll is cut off.
    /// </summary>
    internal static readonly TimeSpan PollTryTimeLimit = PollTimeLimit - TimeSpan.FromSeconds(1);

    /// <summary>
    /// The most parked runs one signal reads at a time, and for a trigger that reads the truth the most it
    /// resumes itself. The rest are marked due for the runner, so a signal from the projection daemon does
    /// a bounded amount of work however many runs wait on one key.
    /// </summary>
    public const int MaxSignalFanOut = 50;

    /// <summary>What a step that would pass the bound is told.</summary>
    public static string AtTheBound(int limit) =>
        $"This tenant already has {limit} runs waiting, the most it may have, so this step did not wait.";

    /// <summary>What a step that would pass the polling bound is told.</summary>
    public static string AtThePollingBound(int limit) =>
        $"This tenant already has {limit} runs polling, the most it may have, so this step did not wait.";

    /// <summary>The setting, or the default when it is missing or not between 1 and 1000.</summary>
    public static int MaxPollingRuns(Microsoft.Extensions.Configuration.IConfiguration? config)
    {
        var set = config?.GetValue<int?>(MaxPollingRunsKey);
        return set is > 0 and <= 1000 ? set.Value : DefaultMaxPollingRuns;
    }

    /// <summary>
    /// What is wrong with asking for a poll every <paramref name="every"/> in a wait that has <paramref name="remaining"/>
    /// left, or null when it is fine. Names the bound and echoes no value the author wrote.
    /// </summary>
    public static string? PollProblem(TimeSpan every, TimeSpan remaining)
    {
        if (every < MinPollInterval || every > MaxPollInterval)
        {
            return $"The poll interval must be from {DescribePoll(MinPollInterval)} to {DescribePoll(MaxPollInterval)}.";
        }

        var polls = PollsIn(remaining, every);
        return polls > MaxPollsPerWait
            ? $"Timeout over the poll interval is {polls} polls, more than the {MaxPollsPerWait} a wait may make."
            : null;
    }

    /// <summary>How many polls fit in <paramref name="remaining"/> at one every <paramref name="every"/>, counting the one a final interval makes.</summary>
    public static long PollsIn(TimeSpan remaining, TimeSpan every) =>
        every <= TimeSpan.Zero ? long.MaxValue : (long)Math.Ceiling(remaining.TotalSeconds / every.TotalSeconds);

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

    // The owner's words are 1 minute to 24 hours, so a day is written as hours here.
    private static string DescribePoll(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{span.TotalHours:0}h" : $"{span.TotalMinutes:0}m";

    private static string Describe(TimeSpan span) =>
        span.TotalDays >= 1 ? $"{span.TotalDays:0}d" : span.TotalHours >= 1 ? $"{span.TotalHours:0}h" : $"{span.TotalMinutes:0}m";
}
