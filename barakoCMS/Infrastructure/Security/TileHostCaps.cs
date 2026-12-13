using System.Globalization;

namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// How many dashboard tile fetches run at once on the whole host, and how many more wait for a place. They are settings
/// because a host with a larger database connection pool can run more. The per-user numbers stay fixed
/// (<see cref="RateLimitSetup.ScreenTileUserRunning"/>), and there is no share for a tenant.
/// </summary>
internal readonly record struct TileHostCaps(int Running, int Waiting)
{
    public const string RunningKey = "Screens:TileFetches:HostRunning";
    public const string WaitingKey = "Screens:TileFetches:HostWaiting";

    /// <summary>The numbers the host used before these were settings, so a host that sets nothing behaves as it did.</summary>
    public const int DefaultRunning = 20;

    public const int DefaultWaiting = 40;

    /// <summary>Above these a number is a typing mistake, not a plan.</summary>
    public const int MaxRunning = 1000;

    public const int MaxWaiting = 10000;

    public static TileHostCaps Defaults => new(DefaultRunning, DefaultWaiting);

    /// <summary>
    /// Reads and validates both settings. The least running is the per-user number: a host that runs fewer than one user may
    /// run would make that cap mean nothing. Waiting may be 0, which is no queue. Throws with the setting named.
    /// </summary>
    public static TileHostCaps Read(IConfiguration configuration) => new(
        Number(configuration[RunningKey], RunningKey, DefaultRunning, RateLimitSetup.ScreenTileUserRunning, MaxRunning,
            "The least is the number one user may run at once, or that cap means nothing."),
        Number(configuration[WaitingKey], WaitingKey, DefaultWaiting, 0, MaxWaiting, "0 means no queue."));

    private static int Number(string? raw, string key, int fallback, int least, int most, string why)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"{key} is '{raw}', which is not a whole number. Set a whole number from {least} to {most}, or remove it to keep {fallback}.");
        }

        if (value < least || value > most)
        {
            throw new InvalidOperationException($"{key} is {value}, and it has to be from {least} to {most}. {why} Remove it to keep {fallback}.");
        }

        return value;
    }
}
