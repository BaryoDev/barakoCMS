namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// The solution package file a tenant installed, kept as it was installed. One row per tenant, at
/// <see cref="SingletonId"/>, written in the same transaction as its <see cref="TenantPackage"/> row.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Json"/> is the canonical text <see cref="PackageHash"/> hashed, so the text and the
/// recorded hash can be checked against each other. A record can exist without a file, and a file is
/// the record's baseline only when <see cref="Sha256"/> equals the record's hash.
/// </para>
/// <para>
/// No package route returns it, and nothing writes it to a log or an audit entry. A tenant export
/// archive, which only a platform administrator can start and download, carries it as stored, since a
/// package may not carry a credential. The store keeps it per tenant, so it has no tenant member of
/// its own.
/// </para>
/// </remarks>
internal sealed class TenantPackageFile
{
    public static readonly Guid SingletonId = new("c3e5a7b9-2d4f-4b6c-9e8a-0f1b2c3d4e5f");

    public Guid Id { get; set; } = SingletonId;

    /// <summary>The file as canonical JSON, at most <see cref="PackageInstaller.MaxBytes"/> bytes.</summary>
    public string Json { get; set; } = string.Empty;

    /// <summary>SHA-256 of <see cref="Json"/> in lowercase hex, the hash the record holds for the file.</summary>
    public string Sha256 { get; set; } = string.Empty;
}
