namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// The settings of scratch tenants, read from <c>Config:Tests</c>. A value outside its range stops the
/// host at start, because a typing mistake should not quietly become some other number.
/// </summary>
/// <param name="MaxRunning">Scratch runs allowed at once on the whole deployment, counted from the ledger.</param>
/// <param name="RunTimeout">How long a run may last. The ledger lease is this plus <see cref="LeaseGrace"/>.</param>
/// <param name="JanitorInterval">Time between two janitor passes.</param>
/// <param name="JanitorBatch">Ledger rows one janitor pass cleans.</param>
internal sealed record ScratchOptions(int MaxRunning, TimeSpan RunTimeout, TimeSpan JanitorInterval, int JanitorBatch)
{
    public const string MaxRunningKey = "Config:Tests:MaxRunning";
    public const string RunTimeoutSecondsKey = "Config:Tests:RunTimeoutSeconds";
    public const string JanitorSecondsKey = "Config:Tests:JanitorSeconds";
    public const string JanitorBatchKey = "Config:Tests:JanitorBatch";

    public const int MaxRunningLimit = 8;
    public const int RunTimeoutSecondsLimit = 300;
    public const int JanitorSecondsLimit = 86_400;
    public const int JanitorSecondsLeast = 5;
    public const int JanitorBatchLimit = 100;

    /// <summary>Added to the run timeout for the lease, so a run that ends at its timeout is never taken for dead.</summary>
    public static readonly TimeSpan LeaseGrace = TimeSpan.FromSeconds(60);

    /// <summary>How long clean up gets after a run ends, before it is left to the janitor.</summary>
    public static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(30);

    public static ScratchOptions From(IConfiguration configuration) => new(
        Read(configuration, MaxRunningKey, 1, 1, MaxRunningLimit),
        TimeSpan.FromSeconds(Read(configuration, RunTimeoutSecondsKey, 120, 1, RunTimeoutSecondsLimit)),
        TimeSpan.FromSeconds(Read(configuration, JanitorSecondsKey, 60, JanitorSecondsLeast, JanitorSecondsLimit)),
        Read(configuration, JanitorBatchKey, 5, 1, JanitorBatchLimit));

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
