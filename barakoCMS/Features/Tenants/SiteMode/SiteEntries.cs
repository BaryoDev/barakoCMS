using barakoCMS.Features.Site.ShareLinks;
using barakoCMS.Models;
using Marten;
using ContentDoc = barakoCMS.Models.Content;

namespace barakoCMS.Features.Tenants.SiteMode;

/// <summary>Which of a tenant's site entries a site mode is read from and written to.</summary>
/// <remarks>
/// The entry delivery and the tenant list read: among the published ones a Private entry wins,
/// because <see cref="barakoCMS.Infrastructure.Multitenancy.PrivateSite"/> fails closed on any of
/// them, and otherwise the newest. The session passed in is the tenant's own, so the answer is
/// never another tenant's entry.
/// </remarks>
internal static class SiteEntries
{
    /// <summary>A bound on the read. The site type is a singleton, so a tenant holds one or a few.</summary>
    private const int MaxRead = 50;

    public static async Task<ContentDoc?> FindAsync(IQuerySession tenantSession, CancellationToken ct)
    {
        var published = await tenantSession.Query<ContentDoc>()
            .Where(c => c.ContentType == ShareLinkKeys.SiteType && c.Status == ContentStatus.Published)
            .OrderByDescending(c => c.CreatedAt)
            .Take(MaxRead)
            .ToListAsync(ct);

        return published.FirstOrDefault(IsPrivate) ?? published.FirstOrDefault();
    }

    /// <summary>Any key spelled <c>Mode</c> in any case holding <c>Private</c> in any case, as the delivery gate reads it.</summary>
    private static bool IsPrivate(ContentDoc entry) =>
        entry.Data.Any(kv => string.Equals(kv.Key, "Mode", StringComparison.OrdinalIgnoreCase)
            && string.Equals(kv.Value?.ToString()?.Trim(), "private", StringComparison.OrdinalIgnoreCase));

    /// <summary>The stored <c>Mode</c>, found under any spelling of the key, trimmed, or null when blank.</summary>
    public static string? ModeOf(ContentDoc entry)
    {
        return entry.Data
            .Where(kv => string.Equals(kv.Key, "Mode", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value?.ToString()?.Trim())
            .FirstOrDefault(v => !string.IsNullOrEmpty(v));
    }

    /// <summary>The entry's data with every spelling of <c>Mode</c> replaced by one, so no stale spelling stays to be read.</summary>
    public static Dictionary<string, object> WithMode(ContentDoc entry, string mode)
    {
        var data = entry.Data
            .Where(kv => !string.Equals(kv.Key, "Mode", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        data["Mode"] = mode;
        return data;
    }
}
