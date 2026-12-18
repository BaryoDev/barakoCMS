using barakoCMS.Features.Config.Packages;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Numbering;
using barakoCMS.Models;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// The order an import writes its sources in. Fixed when the job is made, so every run of a job reads the same list.
/// </summary>
/// <remarks>
/// Definitions go first, so the rows that follow find what they name. Every other source follows by name, ordinal.
/// The two settings that send something once they exist (mail and the CDN purge) go late, and each is a source of its
/// own and so a chunk of its own: the commit that makes <c>CdnPurgeSettings</c> exist writes nothing a purge could follow.
/// The tenant row is applied after the rows it describes, and the number counters are last.
/// </remarks>
internal static class TenantImportOrder
{
    /// <summary>Sources written first, in this order.</summary>
    private static readonly string[] First =
    [
        typeof(ContentTypeDefinition).FullName!,
        typeof(ContentTypeSourcingPolicy).FullName!,
        typeof(LocaleSettings).FullName!,
        typeof(Role).FullName!,
        typeof(UserGroup).FullName!,
        typeof(TenantSettings).FullName!,
    ];

    /// <summary>Sources written late, in this order, after every source that is not named here.</summary>
    private static readonly string[] Late =
    [
        typeof(EmailSettings).FullName!,
        typeof(CdnPurgeSettings).FullName!,
    ];

    private static readonly string TenantRow = typeof(Tenant).FullName!;

    /// <summary>The members come after every other written source, so a failure in a cheaper source has made no account, and before the files, whose owners are members.</summary>
    private static readonly string MemberRow = typeof(Membership).FullName!;

    /// <summary>Every name this table places, for a test that fails when one no longer names a source. The stored file is the Files module's, which a host may not run.</summary>
    internal static IReadOnlyList<string> Named { get; } = [.. First, .. Late, MemberRow, TenantRow, NumberCounterTable.Name];

    /// <summary>Where a source is written: a rank, then its name. A source nobody named is in the middle, by name.</summary>
    public static (int Rank, string Name) KeyOf(string sourceName)
    {
        var first = Array.IndexOf(First, sourceName);
        if (first >= 0)
        {
            return (first, string.Empty);
        }

        var late = Array.IndexOf(Late, sourceName);
        return sourceName switch
        {
            _ when late >= 0 => (1_000 + late, string.Empty),
            _ when string.Equals(sourceName, MemberRow, StringComparison.Ordinal) => (1_400, string.Empty),
            _ when string.Equals(sourceName, CoreTenantImportPolicies.StoredFileSource, StringComparison.Ordinal) => (1_500, string.Empty),
            _ when string.Equals(sourceName, TenantRow, StringComparison.Ordinal) => (2_000, string.Empty),
            _ when string.Equals(sourceName, NumberCounterTable.Name, StringComparison.Ordinal) => (3_000, string.Empty),
            _ => (500, sourceName),
        };
    }

    /// <summary>The names in the order they are written.</summary>
    public static IReadOnlyList<string> Sort(IEnumerable<string> sourceNames) =>
        [.. sourceNames.OrderBy(n => KeyOf(n).Rank).ThenBy(n => KeyOf(n).Name, StringComparer.Ordinal)];
}
