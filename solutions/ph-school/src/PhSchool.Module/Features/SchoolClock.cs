namespace PhSchool.Module.Features;

/// <summary>Today where the school is.</summary>
internal static class SchoolClock
{
    // The Philippines keeps one offset all year.
    private static readonly TimeSpan PhilippineTime = TimeSpan.FromHours(8);

    public static DateOnly Today(this TimeProvider clock) => DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(PhilippineTime).DateTime);
}
