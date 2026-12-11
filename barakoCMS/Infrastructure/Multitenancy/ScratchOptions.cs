namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// The settings of scratch tenants, read from <c>Config:Tests</c>. A value outside its range stops the
/// host at start, because a typing mistake should not quietly become some other number.
/// </summary>
/// <param name="MaxRunning">Scratch runs allowed at once on the whole deployment, counted from the ledger.</param>
/// <param name="RunTimeout">How long a run may last. The ledger lease is this plus <see cref="LeaseGrace"/>.</param>
/// <param name="JanitorInterval">Time between two janitor passes.</param>
/// <param name="JanitorBatch">Ledger rows one janitor pass cleans. At least <paramref name="MaxRunning"/>.</param>
/// <param name="StuckAfterPasses">Janitor passes that leave a ledger row uncleaned before one error is logged for it.</param>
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
        var maxRunning = Read(configuration, MaxRunningKey, 1, 1, MaxRunningLimit);
        var batch = Read(configuration, JanitorBatchKey, Math.Max(5, maxRunning), 1, JanitorBatchLimit);

        // A pass that cleans fewer rows than the ledger can hold could leave a row waiting behind a stuck one for good.
        if (batch < maxRunning)
        {
            throw new InvalidOperationException(
                $"{JanitorBatchKey} must be at least {MaxRunningKey} ({maxRunning}), and is {batch}.");
        }

        return new(
            maxRunning,
            TimeSpan.FromSeconds(Read(configuration, RunTimeoutSecondsKey, 120, 1, RunTimeoutSecondsLimit)),
            TimeSpan.FromSeconds(Read(configuration, JanitorSecondsKey, 60, JanitorSecondsLeast, JanitorSecondsLimit)),
            batch,
            Read(configuration, StuckAfterPassesKey, StuckAfterPassesDefault, 1, StuckAfterPassesLimit));
    }

    private static int Read(IConfiguration configuration, string key, int fallback, int least, int most)
    {
        var value = configuration.GetValue(key, fallback);
        if (value < least || value > most)
        {
            throw new InvalidOperationException($"{key} must be between {least} and {most}, and is {value}.");
        }

        return value;
    }
}
