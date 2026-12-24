using System.Globalization;

namespace PhSchool.Module.Features;

/// <summary>Today where the school is.</summary>
internal static class SchoolClock
{
    // The Philippines keeps one offset all year.
    private static readonly TimeSpan PhilippineTime = TimeSpan.FromHours(8);

    /// <summary>Now, written so that a later moment also sorts later as text.</summary>
    public static string Now(this TimeProvider clock) =>
        clock.GetUtcNow().ToOffset(PhilippineTime).ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    public static DateOnly Today(this TimeProvider clock) => DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(PhilippineTime).DateTime);
}
