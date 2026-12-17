using System.Text.RegularExpressions;
using barakoCMS.Features.Tenants.Exports;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// The setting of a tenant import, read from <c>Tenants:Import</c>. With no directory the feature is off and
/// the route says so, so a host that sets nothing behaves as it did before.
/// </summary>
/// <param name="Directory">The folder an operator copies archives into. A volume every replica mounts.</param>
internal sealed record TenantImportOptions(string? Directory)
{
    public const string DirectoryKey = "Tenants:Import:Directory";

    private static readonly Regex BareName = new(@"\A[A-Za-z0-9._-]{1,196}\.zip\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public bool Configured => !string.IsNullOrWhiteSpace(Directory);

    public static TenantImportOptions From(IConfiguration configuration) =>
        new(string.IsNullOrWhiteSpace(configuration[DirectoryKey]) ? null : configuration[DirectoryKey]);

    /// <summary>A bare file name: letters, digits, dot, dash and underscore, ending in <c>.zip</c>, at most 200 characters.</summary>
    public static bool IsValidFileName(string? name) => name is not null && name.Length <= 200 && BareName.IsMatch(name);

    /// <summary>
    /// The path of a file inside the folder. The name has to be a valid bare name, and the path is checked to stay
    /// under the folder with the rule the export uses for its own paths.
    /// </summary>
    /// <exception cref="ArgumentException">The name is not a valid bare name.</exception>
    public string PathOf(string file)
    {
        if (!Configured || !IsValidFileName(file))
        {
            throw new ArgumentException("An import file is a bare .zip name in the configured folder.", nameof(file));
        }

        var root = Path.GetFullPath(Directory!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return TenantExportPaths.Inside(root, Path.Combine(root, file));
    }
}

/// <summary>
/// The bounds an import applies to a file it did not write, in one place. The byte limits are the export's own
/// (<c>Tenants:Export:MaxBytes</c> and <c>PartMaxBytes</c>), so an archive this host could export it can check. The
/// rest are fixed in code and have no setting.
/// </summary>
internal static class TenantImportLimits
{
    /// <summary>Entries an archive may hold. Read from the end of the zip before its directory is loaded, so a lie costs nothing.</summary>
    public const long MaxEntries = 1_000_000;

    /// <summary>The most bytes a central directory may take: every entry at a longest name, a small extra field and its 46 byte header.</summary>
    public const long MaxDirectoryBytes = MaxEntries * (46 + MaxEntryName + 256);

    /// <summary>How deep the manifest's JSON may nest.</summary>
    public const int MaxJsonDepth = 32;

    /// <summary>Refusals a plan lists.</summary>
    public const int MaxRefusals = 50;

    /// <summary>Sources, and skipped sources, a manifest may list.</summary>
    public const int MaxSources = 1000;

    /// <summary>The most rows a source may state. A larger number is refused, and shown as this, so no sum of rows can overflow.</summary>
    public const long MaxRows = 1_000_000_000_000;

    /// <summary>The length a text from the archive is cut to before it is shown.</summary>
    public const int MaxText = 200;

    /// <summary>How deep the JSON of one row may nest. The default of the JSON reader, written here so it is a decision and not an accident.</summary>
    public const int MaxRowDepth = 64;

    /// <summary>The most entries of a tenant's branding an import keeps. The rest are dropped and counted.</summary>
    public const int MaxBrandingEntries = 20;

    /// <summary>The longest series and period of a number counter an import writes, in characters.</summary>
    public const int MaxCounterText = 200;

    /// <summary>The longest entry name an archive may use.</summary>
    public const int MaxEntryName = 200;

    /// <summary>The most member rows an import takes in. A plan with more is refused before anything is claimed. A constant and not a setting.</summary>
    public const long MaxMemberRows = 100_000;
}
