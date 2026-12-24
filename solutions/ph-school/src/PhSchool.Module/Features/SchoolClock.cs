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

    /// <summary>A day as people read it, such as 14 Jun 2027.</summary>
    public static string InWords(this DateOnly day) => day.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>How many, such as "1 mark" or "3 marks".</summary>
    public static string Counted(this int number, string one) => FormattableString.Invariant($"{number} {one}{(number == 1 ? "" : "s")}");

    public static DateOnly Today(this TimeProvider clock) => DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(PhilippineTime).DateTime);
}
