using barakoCMS.Features.Site.ShareLinks;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;
using ContentDoc = barakoCMS.Models.Content;

namespace barakoCMS.Features.Tenants.SiteMode;

/// <summary>The site entry a mode is read from and written to, and whether there is more than one to choose from.</summary>
internal sealed record SiteEntrySelection(ContentDoc? Entry, bool Several);

/// <summary>Which of a tenant's site entries a site mode is read from and written to.</summary>
/// <remarks>
/// Selected as delivery selects: published entries of the <c>site</c> type, oldest first, and a
/// Private one found by <see cref="barakoCMS.Infrastructure.Multitenancy.PrivateSite"/> itself, so
/// the answer cannot drift from what the tenant list and the delivery gate read. With one published
/// entry that is the entry. With several, delivery fails closed on any Private one, so no single
/// entry's mode is the tenant's, and <see cref="SiteEntrySelection.Several"/> says so. The session
/// passed in is the tenant's own, so the answer is never another tenant's entry.
/// </remarks>
internal static class SiteEntries
{
    public const string DefaultTenantMessage =
        "The default tenant is not a registered tenant. Its site mode is on its own site entry, through /api/contents.";

    public static async Task<SiteEntrySelection> FindAsync(IQuerySession tenantSession, CancellationToken ct)
    {
        // Two are enough to know there is more than one, and bound the read.
        var published = await tenantSession.Query<ContentDoc>()
            .Where(c => c.ContentType == ShareLinkKeys.SiteType && c.Status == ContentStatus.Published)
            .OrderBy(c => c.CreatedAt)
            .Take(2)
            .ToListAsync(ct);

        if (published.Count < 2)
        {
            return new SiteEntrySelection(published.FirstOrDefault(), false);
        }

        return new SiteEntrySelection(await PrivateSite.FindPrivateEntryAsync(tenantSession, ct) ?? published[0], true);
    }

    /// <summary>
    /// Whether the entry already stores this mode and nothing else under any spelling of the key, so a
    /// write of it would change nothing.
    /// </summary>
    public static bool Holds(ContentDoc entry, string mode)
    {
        var spellings = entry.Data.Where(kv => string.Equals(kv.Key, "Mode", StringComparison.OrdinalIgnoreCase)).ToList();
        return spellings is [{ Key: "Mode" } only] && string.Equals(only.Value?.ToString(), mode, StringComparison.Ordinal);
    }

    /// <summary>Whether the data, after the write rule has put back what the caller may not set, still carries the mode asked for.</summary>
    public static bool HoldsAfterWrite(Dictionary<string, object> data, string mode) =>
        data.TryGetValue("Mode", out var held) && string.Equals(held?.ToString(), mode, StringComparison.Ordinal);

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
