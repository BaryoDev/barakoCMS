namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// The slug rule for scratch tenants: the short lived tenants the host makes to run something in
/// isolation and removes again. The rule lives here and nowhere else.
/// </summary>
/// <remarks>
/// A scratch tenant has no <see cref="Models.Tenant"/> row. Its rows sit in the partition and the slug
/// keyed tables under its slug, for as long as a run lasts. No real tenant can have a slug that starts
/// with <see cref="Prefix"/>: a handle is refused when it does, so a slug that passes
/// <see cref="IsScratch"/> is never a customer's. Background passes that list tenants leave a scratch
/// slug out, and a module that keeps its own list of tenant slugs should do the same.
/// </remarks>
public static class ScratchTenants
{
    /// <summary>What every scratch slug starts with, and what no tenant handle may start with.</summary>
    public const string Prefix = "cfgtest-";

    /// <summary>How many hexadecimal characters follow the prefix.</summary>
    public const int SuffixLength = 20;

    /// <summary>
    /// Whether the slug (or Marten tenant id) is a scratch tenant's. The start of the text decides,
    /// compared exactly: a slug that only contains the prefix is a real tenant's.
    /// </summary>
    public static bool IsScratch(string? slug) =>
        slug is not null && slug.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>A new scratch slug: the prefix and 20 hexadecimal characters of a fresh Guid. It is a valid handle shape.</summary>
    public static string NewSlug() => Prefix + Guid.NewGuid().ToString("N")[..SuffixLength];
}
