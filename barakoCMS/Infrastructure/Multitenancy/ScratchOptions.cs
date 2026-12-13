namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// The settings of scratch tenants, read from <c>Config:Tests</c>. A value outside its range stops the
/// host at start, because a typing mistake should not quietly become some other number.
/// </summary>
/// <param name="MaxRunning">Scratch runs allowed at once on the whole deployment, counted from the ledger.</param>
/// <param name="RunTimeout">How long a run may last. The ledger lease is this plus <see cref="LeaseGrace"/>.</param>
/// <param name="JanitorInterval">Time between two janitor passes.</param>
/// <param name="JanitorBatch">
/// Ledger rows one janitor pass cleans, and the most rows the ledger may hold, stuck ones included: a run is refused at
/// that many, so one pass reaches every row. At least <paramref name="MaxRunning"/>.
/// </param>
/// <param name="StuckAfterPasses">Janitor passes that leave a ledger row uncleaned before one error is logged for it, and before it stops counting toward admission.</param>
internal sealed record ScratchOptions(
    int MaxRunning, TimeSpan RunTimeout, TimeSpan JanitorInterval, int JanitorBatch, int StuckAfterPasses = ScratchOptions.StuckAfterPassesDefault)
{
    public const string MaxRunningKey = "Config:Tests:MaxRunning";
    public const string RunTimeoutSecondsKey = "Config:Tests:RunTimeoutSeconds";
    public const string JanitorSecondsKey = "Config:Tests:JanitorSeconds";
    public const string JanitorBatchKey = "Config:Tests:JanitorBatch";
    public const string StuckAfterPassesKey = "Config:Tests:StuckAfterPasses";

    public const int MaxRunningLimit = 8;
    public const int RunTimeoutSecondsLimit = 300;
    public const int JanitorSecondsLimit = 86_400;
    public const int JanitorSecondsLeast = 5;
    public const int JanitorBatchLimit = 100;
    public const int StuckAfterPassesDefault = 5;
    public const int StuckAfterPassesLimit = 1000;

    /// <summary>Added to the run timeout for the lease, so a run that ends at its timeout is never taken for dead.</summary>
    public static readonly TimeSpan LeaseGrace = TimeSpan.FromSeconds(60);

    /// <summary>How long clean up gets after a run ends, before it is left to the janitor.</summary>
    public static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(30);

    public static ScratchOptions From(IConfiguration configuration)
    {
        var maxRunning = Within(MaxRunningKey, configuration.GetValue(MaxRunningKey, 1), 1, MaxRunningLimit);
        var batch = Within(JanitorBatchKey, configuration.GetValue(JanitorBatchKey, DefaultBatch(maxRunning)), 1, JanitorBatchLimit);

        // The batch is also the ledger's ceiling, so it must hold every run that may go at once.
        if (batch < maxRunning)
        {
            throw new InvalidOperationException(
                $"{JanitorBatchKey} must be at least {MaxRunningKey} ({maxRunning}), and is {batch}.");
        }

        return new(
            maxRunning,
            TimeSpan.FromSeconds(Within(RunTimeoutSecondsKey, configuration.GetValue(RunTimeoutSecondsKey, 120), 1, RunTimeoutSecondsLimit)),
            TimeSpan.FromSeconds(Within(
                JanitorSecondsKey, configuration.GetValue(JanitorSecondsKey, 60), JanitorSecondsLeast, JanitorSecondsLimit)),
            batch,
            Within(StuckAfterPassesKey, configuration.GetValue(StuckAfterPassesKey, StuckAfterPassesDefault), 1, StuckAfterPassesLimit));
    }

    /// <summary>
    /// The batch, and so the ledger's ceiling, when none is set: twice the cap and at least 5, so there is room above the
    /// running cap for stuck rows, which stop counting toward it. At most the limit.
    /// </summary>
    internal static int DefaultBatch(int maxRunning) => Math.Min(JanitorBatchLimit, Math.Max(5, 2 * maxRunning));

    /// <summary>The value, or a throw naming <paramref name="key"/> when it is outside its bound. The caller reads the key by its constant, so the settings page check can see it.</summary>
    private static int Within(string key, int value, int least, int most)
    {
        if (value < least || value > most)
        {
            throw new InvalidOperationException($"{key} must be between {least} and {most}, and is {value}.");
        }

        return value;
    }
}
