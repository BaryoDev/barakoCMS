using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// Custom domain to tenant slug, resolved on every request.
/// </summary>
/// <remarks>
/// Built once and held in memory rather than queried per request. Tenant domains change when an
/// operator edits a tenant, which is rare; a database round trip on the hot path to answer a
/// question whose answer almost never changes is not a trade worth making.
///
/// A domain may belong to exactly one tenant. Allowing two would make resolution depend on
/// enumeration order, which is the same silent-wrong-answer shape as the bug this exists to fix, so
/// construction throws instead.
/// </remarks>
public sealed class TenantDomainMap
{
    public static readonly TenantDomainMap Empty = new(Array.Empty<(string, string)>(), [], []);

    private readonly Dictionary<string, string> _bySlug;
    private readonly HashSet<string> _activeSlugs;
    private readonly Dictionary<string, TenantStatus> _paused;
    private readonly Dictionary<string, string> _pausedByDomain;

    /// <param name="entries">Each active tenant's registered domains.</param>
    /// <param name="activeSlugs">
    /// The slug of every active tenant, with or without a domain, exactly as stored. It rides in the
    /// same cached object so that whether a slug is a tenant and which domain names it are read
    /// from one snapshot and dropped together.
    /// </param>
    /// <param name="paused">
    /// Every registered tenant that is not Active, with its status and domains. Its domains still
    /// resolve to it, so a request on one is refused as that tenant's instead of falling through to
    /// the default tenant, but <see cref="Find"/> does not return them: CORS and the TLS ask treat
    /// such a domain as nobody's.
    /// </param>
    public TenantDomainMap(
        IEnumerable<(string Domain, string Slug)> entries,
        IEnumerable<string> activeSlugs,
        IEnumerable<(string Slug, TenantStatus Status, IReadOnlyCollection<string> Domains)> paused)
    {
        // Ordinal, and nothing lowercased here: the token issuer matches the stored slug exactly
        // against the lowercased one it is asked for, and the two answers have to agree.
        _activeSlugs = new HashSet<string>(activeSlugs, StringComparer.Ordinal);
        _bySlug = Index(entries);
        _paused = new Dictionary<string, TenantStatus>(StringComparer.Ordinal);
        var pausedEntries = new List<(string, string)>();
        foreach (var (slug, status, domains) in paused)
        {
            if (string.IsNullOrWhiteSpace(slug) || status == TenantStatus.Active)
                continue;
            _paused[slug] = status;
            pausedEntries.AddRange(domains.Select(d => (d, slug)));
        }

        _pausedByDomain = Index(pausedEntries);
    }

    private static Dictionary<string, string> Index(IEnumerable<(string Domain, string Slug)> entries)
    {
        var bySlug = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (domain, slug) in entries)
        {
            var key = Normalise(domain);
            if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(slug))
                continue;

            if (bySlug.TryGetValue(key, out var existing) && !existing.Equals(slug, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Domain '{key}' is registered to both '{existing}' and '{slug}'. "
                    + "A domain must belong to exactly one tenant.");

            bySlug[key] = slug.Trim().ToLowerInvariant();
        }

        return bySlug;
    }

    public int Count => _bySlug.Count;

    /// <summary>Whether <paramref name="slug"/>, trimmed and lowercased, is an active tenant's.</summary>
    public bool IsActiveTenant(string? slug) => slug is not null && _activeSlugs.Contains(slug);

    /// <summary>
    /// The status of a registered tenant that is not Active, or null for an active tenant and for a
    /// slug nobody registered. Matched exactly, like <see cref="IsActiveTenant"/>.
    /// </summary>
    public TenantStatus? PausedStatus(string? slug) =>
        slug is not null && _paused.TryGetValue(slug, out var status) ? status : null;

    private IReadOnlyDictionary<string, TenantSubmissionPolicy> _submission =
        new Dictionary<string, TenantSubmissionPolicy>(StringComparer.Ordinal);

    /// <summary>
    /// The submission policy of each active tenant with Open sign-up that names a rate limit, by slug as stored. It
    /// rides in this snapshot so a registration reads it with no database read, and drops with the
    /// map whenever a tenant is written.
    /// </summary>
    internal IReadOnlyDictionary<string, TenantSubmissionPolicy> Submission
    {
        init => _submission = value;
    }

    /// <summary>
    /// The submission policy of an active tenant that names a rate limit, or null for every other
    /// slug: the default tenant, one nobody registered, one that is not Active, one whose sign-up is not
    /// Open (a registration does not join it), and one that names none.
    /// </summary>
    internal TenantSubmissionPolicy? SubmissionOf(string? slug) =>
        slug is not null && _submission.TryGetValue(slug, out var policy) ? policy : null;

    /// <summary>The slug of the paused tenant a host is a domain of, or null.</summary>
    public string? FindPaused(string? host)
    {
        var key = Normalise(host);
        return key is not null && _pausedByDomain.TryGetValue(key, out var slug) ? slug : null;
    }

    /// <summary>The active tenant slug for a host, or null if the host is not an active tenant's domain.</summary>
    public string? Find(string? host)
    {
        var key = Normalise(host);
        return key is not null && _bySlug.TryGetValue(key, out var slug) ? slug : null;
    }

    /// <summary>
    /// Lower-cases, drops the fully qualified trailing dot, strips any port, and treats a leading
    /// <c>www.</c> as the same site.
    /// </summary>
    /// <remarks>
    /// The <c>www</c> rule is here rather than at the call site because both halves of the comparison
    /// have to agree. Normalising only the incoming host would mean a tenant that registered
    /// "www.abc.com" could never be found.
    /// </remarks>
    internal static string? Normalise(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return null;

        var value = host.Trim().ToLowerInvariant();

        var colon = value.IndexOf(':');
        if (colon >= 0)
            value = value[..colon];

        value = value.TrimEnd('.');

        if (value.StartsWith("www.", StringComparison.Ordinal))
            value = value[4..];

        return value.Length == 0 ? null : value;
    }
}
