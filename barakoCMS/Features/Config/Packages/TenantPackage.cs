namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// Which solution package a tenant runs, and at which version. One row per tenant, at
/// <see cref="SingletonId"/>.
/// </summary>
/// <remarks>
/// <para>
/// A label and nothing more. The configuration the package carried is stored as it always is, and no
/// route reads this row to decide what a caller may do. Dropping the row leaves the tenant exactly as
/// it is, and a tenant that was configured by hand has none. The store keeps it per tenant, so it
/// has no tenant member of its own.
/// </para>
/// <para>
/// The row is versioned by the store (optimistic concurrency), so an upgrade that read it and finds
/// it written by another request in the meantime fails at the write and rolls back.
/// </para>
/// </remarks>
internal sealed class TenantPackage
{
    public static readonly Guid SingletonId = new("b2d4f6a8-1c3e-4a5b-8d7f-9e0a1b2c3d4e");

    public Guid Id { get; set; } = SingletonId;

    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public string? Title { get; set; }

    /// <summary>The hash <see cref="PackageHash"/> gave the file that was installed.</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>What the package said it needs, as it said it.</summary>
    public PackageRequires Requires { get; set; } = new();

    /// <summary>The version of this server when the package was installed.</summary>
    public string CoreVersionAtInstall { get; set; } = string.Empty;

    /// <summary>The sections the package carried.</summary>
    public List<string> Sections { get; set; } = [];

    public DateTime InstalledAt { get; set; }

    public Guid? InstalledById { get; set; }

    public string? InstalledBy { get; set; }

    /// <summary>The version the tenant ran before its last upgrade. Null for a record that was never upgraded.</summary>
    public string? PreviousVersion { get; set; }

    /// <summary>When the last upgrade was applied. The fields above that say who installed and when stay the first install's.</summary>
    public DateTime? UpgradedAt { get; set; }

    public Guid? UpgradedById { get; set; }

    public string? UpgradedBy { get; set; }
}

/// <summary>What a solution package needs: a range of server versions, and a range for each module.</summary>
internal sealed class PackageRequires
{
    public string? Core { get; set; }

    /// <summary>Module name to range. An empty range means the module has to be installed and enabled, at any version.</summary>
    public Dictionary<string, string> Modules { get; set; } = new(StringComparer.Ordinal);
}
