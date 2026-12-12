using System.Text.Json.Serialization;

namespace barakoCMS.Features.Config.Packages;

/// <summary>What <c>plan</c> and <c>install</c> answer: the file's identity, and the plan the engine ran for it.</summary>
internal sealed class PackageRunResponse
{
    /// <summary>The file, or null when it could not be read far enough to name it.</summary>
    public PackageIdentity? Package { get; set; }

    /// <summary>The config plan, unchanged. A refusal of the file itself is in its <c>errors</c>.</summary>
    public ConfigPlanResponse Plan { get; set; } = new();

    /// <summary>
    /// How the file differs from the version the tenant runs, for a plan of another version of the
    /// installed package. Left out of every other answer, so those are written as they always were.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UpgradeBlock? Upgrade { get; set; }
}

internal sealed class PackageIdentity
{
    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    /// <summary>SHA-256 of the file as canonical JSON, the hash <c>install</c> takes as <c>expectHash</c>.</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>
    /// What the tenant held before this call: <c>none</c>, <c>same</c>, <c>other-version</c>,
    /// <c>other-content</c> (this version, published with other content) or <c>other-package</c>.
    /// </summary>
    public string State { get; set; } = PackageStates.None;

    /// <summary>How many data steps the file declares, left out when it declares none. No step runs on a first install.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DataSteps { get; set; }
}

internal static class PackageStates
{
    public const string None = "none";

    public const string Same = "same";

    public const string OtherVersion = "other-version";

    public const string OtherContent = "other-content";

    public const string OtherPackage = "other-package";

    public static string Of(TenantPackage? stored, string name, string version, string hash) =>
        stored is null ? None
        : !string.Equals(stored.Name, name, StringComparison.Ordinal) ? OtherPackage
        : !string.Equals(stored.Version, version, StringComparison.Ordinal) ? OtherVersion
        : string.Equals(stored.Hash, hash, StringComparison.Ordinal) ? Same
        : OtherContent;
}

/// <summary>What <c>GET /api/config/packages</c> answers.</summary>
internal sealed class InstalledPackageResponse
{
    /// <summary>The solution package the tenant runs, or null for a tenant that has none.</summary>
    public InstalledPackage? Installed { get; set; }
}

internal sealed class InstalledPackage
{
    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public string? Title { get; set; }

    public string Hash { get; set; } = string.Empty;

    public DateTime InstalledAt { get; set; }

    public string? InstalledBy { get; set; }

    public List<string> Sections { get; set; } = [];

    /// <summary>
    /// True when the file that was installed is kept: a file is stored for this tenant and its digest
    /// is this record's hash. False for a record with no file, or whose stored file is another one.
    /// No package route returns the file. A tenant export archive, which only a platform administrator
    /// can start and download, carries it as stored.
    /// </summary>
    public bool HasBaseline { get; set; }

    /// <summary>The version the tenant ran before its last upgrade, or null when it was never upgraded.</summary>
    public string? PreviousVersion { get; set; }

    /// <summary>When the last upgrade was applied, or null. <c>installedAt</c> and <c>installedBy</c> stay the first install's.</summary>
    public DateTime? UpgradedAt { get; set; }

    public string? UpgradedBy { get; set; }

    public static InstalledPackage From(TenantPackage row, bool hasBaseline) => new()
    {
        Name = row.Name,
        Version = row.Version,
        Title = row.Title,
        Hash = row.Hash,
        InstalledAt = row.InstalledAt,
        InstalledBy = row.InstalledBy,
        Sections = [.. row.Sections],
        HasBaseline = hasBaseline,
        PreviousVersion = row.PreviousVersion,
        UpgradedAt = row.UpgradedAt,
        UpgradedBy = row.UpgradedBy,
    };
}
