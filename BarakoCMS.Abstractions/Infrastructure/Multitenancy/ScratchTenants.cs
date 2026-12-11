namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// The slug rule for scratch tenants: the short lived tenants the host makes to run something in
/// isolation and removes again. The rule lives here and nowhere else.
/// </summary>
/// <remarks>
/// A scratch tenant has no <see cref="Models.Tenant"/> row. Its rows sit in the partition and the slug
/// keyed tables under its slug, for as long as a run lasts. A slug has an underscore, and a tenant handle
/// is lowercase letters, digits and hyphens only (<c>TenantHandles.IsValidHandle</c>, whose format has not
/// changed since it was written), so no tenant has ever been able to hold one and nothing a caller can
/// register is refused for it. Background passes that list tenants leave a scratch slug out, and a module
/// that keeps its own list of tenant slugs should do the same.
/// </remarks>
public static class ScratchTenants
{
    /// <summary>What every scratch slug starts with. The underscore is what no handle can hold.</summary>
    public const string Prefix = "cfgtest_";

    /// <summary>How many lowercase hexadecimal characters follow the prefix.</summary>
    public const int SuffixLength = 20;

    /// <summary>
    /// Whether the slug (or Marten tenant id) has the exact shape of a slug <see cref="NewSlug"/> makes: the prefix and
    /// 20 lowercase hexadecimal characters, nothing before or after. No trimming and no case folding, so text that only
    /// looks like one is not a scratch tenant's.
    /// </summary>
    public static bool IsScratch(string? slug)
    {
        if (slug is null || slug.Length != Prefix.Length + SuffixLength || !slug.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var c in slug.AsSpan(Prefix.Length))
        {
            if (!(c is >= '0' and <= '9' || c is >= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A new scratch slug: the prefix and 20 lowercase hexadecimal characters of a fresh Guid.</summary>
    public static string NewSlug() => Prefix + Guid.NewGuid().ToString("N")[..SuffixLength];
}
