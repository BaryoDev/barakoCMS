namespace barakoCMS.Features.Overview;

/// <summary>
/// The window the counts of <c>GET /api/overview</c> cover, and so the length of the one before it
/// that they are compared with. <c>24h</c> is what the route answered before it took a range.
/// </summary>
internal sealed record OverviewRange(string Key, int Hours)
{
    public static readonly OverviewRange Day = new("24h", OverviewRules.PeriodHours);

    public static readonly IReadOnlyList<OverviewRange> All =
        [Day, new("7d", 7 * 24), new("30d", 30 * 24), new("90d", 90 * 24)];

    public static string Refusal => $"Range must be one of: {string.Join(", ", All.Select(r => r.Key))}.";

    /// <summary>The range named, <see cref="Day"/> when none is named, and null for a name that is not one.</summary>
    public static OverviewRange? Parse(string? key) =>
        key is null ? Day : All.FirstOrDefault(r => r.Key == key);
}
