using barakoCMS.Infrastructure.Multitenancy;

namespace barakoCMS.Features.Tenants.Exports;

/// <summary>
/// The settings of a tenant export, read from <c>Tenants:Export</c>. With no directory the feature is
/// off and the routes say so, so a host that sets nothing behaves as it did before.
/// </summary>
/// <param name="Directory">Where finished archives and the work files of a running export live. A volume every replica mounts.</param>
/// <param name="RetentionHours">How long a finished archive can be downloaded.</param>
/// <param name="BatchSize">Rows read in one query.</param>
/// <param name="MaxBytes">The most an archive may hold, uncompressed, rows and files together.</param>
/// <param name="MaxRunning">How many exports may be queued or running on the deployment at once.</param>
/// <param name="PartMaxBytes">A part of a source closes at this many bytes.</param>
/// <param name="PartMaxRows">A part of a source closes at this many rows.</param>
internal sealed record TenantExportOptions(
    string? Directory, int RetentionHours, int BatchSize, long MaxBytes, int MaxRunning, long PartMaxBytes, int PartMaxRows)
{
    public const string DirectoryKey = "Tenants:Export:Directory";
    public const string RetentionHoursKey = "Tenants:Export:RetentionHours";
    public const string BatchSizeKey = "Tenants:Export:BatchSize";
    public const string MaxBytesKey = "Tenants:Export:MaxBytes";
    public const string MaxRunningKey = "Tenants:Export:MaxRunning";
    public const string PartMaxBytesKey = "Tenants:Export:PartMaxBytes";
    public const string PartMaxRowsKey = "Tenants:Export:PartMaxRows";

    public const long DefaultMaxBytes = 5L * 1024 * 1024 * 1024;
    public const long DefaultPartMaxBytes = 50L * 1024 * 1024;
    public const int DefaultPartMaxRows = 100_000;

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public bool Configured => !string.IsNullOrWhiteSpace(Directory);

    public TimeSpan Retention => TimeSpan.FromHours(RetentionHours);

    public static TenantExportOptions From(IConfiguration configuration) => new(
        NullIfBlank(configuration[DirectoryKey]),
        Math.Max(1, configuration.GetValue(RetentionHoursKey, 24)),
        Math.Max(1, configuration.GetValue(BatchSizeKey, 500)),
        Math.Max(1, configuration.GetValue(MaxBytesKey, DefaultMaxBytes)),
        Math.Max(1, configuration.GetValue(MaxRunningKey, 1)),
        Math.Max(1, configuration.GetValue(PartMaxBytesKey, DefaultPartMaxBytes)),
        Math.Max(1, configuration.GetValue(PartMaxRowsKey, DefaultPartMaxRows)));
}

/// <summary>
/// Every path an export touches, built from a validated handle and a job id and nothing else, so a
/// value from a request or a document can never move a file out of the export directory.
/// </summary>
internal sealed class TenantExportPaths
{
    private readonly string _root;

    public TenantExportPaths(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public string Root => _root;

    /// <summary>The folder of one tenant's archives and work files. The handle has to be a valid handle.</summary>
    public string TenantDirectory(string handle)
    {
        if (!TenantHandles.IsValidHandle(handle))
        {
            throw new ArgumentException("An export folder is named by a valid tenant handle.", nameof(handle));
        }

        return Inside(_root, Path.Combine(_root, handle));
    }

    public string Archive(string handle, Guid jobId) => Inside(TenantDirectory(handle), Path.Combine(TenantDirectory(handle), $"{jobId:N}.zip"));

    public string TempArchive(string handle, Guid jobId) => Inside(TenantDirectory(handle), Path.Combine(TenantDirectory(handle), $"{jobId:N}.zip.tmp"));

    public string WorkDirectory(string handle, Guid jobId) => Inside(TenantDirectory(handle), Path.Combine(TenantDirectory(handle), $"{jobId:N}.work"));

    /// <summary>A part of a source, in the work folder. <paramref name="folder"/> comes from <see cref="SourceFolder"/>.</summary>
    public string PartFile(string workDirectory, string folder, int number) =>
        Inside(workDirectory, Path.Combine(workDirectory, "data", folder, $"part-{number:D4}.ndjson"));

    /// <summary>A contributor's entry in the work folder, or null when the name is not one a contributor may write.</summary>
    public string? EntryFile(string workDirectory, string entryName) =>
        IsContributorEntryName(entryName)
            ? Inside(workDirectory, Path.Combine(workDirectory, "entries", entryName.Replace('/', Path.DirectorySeparatorChar)))
            : null;

    public static string MembersEntry => "members.ndjson";

    public static string ManifestEntry => "manifest.json";

    /// <summary>The folder name for a source in the archive: letters, digits, dot, dash and underscore, so a type's full name stays readable and never carries a separator.</summary>
    public static string SourceFolder(string sourceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        var chars = sourceName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray();
        var folder = new string(chars).Trim('.');
        if (folder.Length == 0 || folder.Contains(".."))
        {
            folder = new string(chars).Replace('.', '_');
        }

        return folder.Length == 0 ? "source" : folder;
    }

    /// <summary>
    /// Whether a contributor may write the entry: a relative path of segments made of letters, digits,
    /// dot, dash and underscore, none empty, <c>.</c> or <c>..</c>, and not under a name the host writes itself, in any case.
    /// </summary>
    public static bool IsContributorEntryName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 200)
        {
            return false;
        }

        // The first segment, compared without regard to case: an archive extracted on a disk that ignores case, or a file
        // named like a folder, would collide with what the host writes.
        var segments = name.Split('/');
        if (segments[0].Equals(ManifestEntry, StringComparison.OrdinalIgnoreCase) || segments[0].Equals(MembersEntry, StringComparison.OrdinalIgnoreCase)
            || segments[0].Equals("data", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || !segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    internal static string Inside(string parent, string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A path left the export folder.");
        }

        return full;
    }
}
