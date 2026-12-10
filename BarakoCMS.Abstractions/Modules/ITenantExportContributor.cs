namespace barakoCMS.Modules;

/// <summary>
/// Work a module does when a tenant is exported, for what the tenant's rows cannot carry: bytes kept
/// outside the database, such as the files the Files module stores. Register one with
/// <c>services.AddScoped&lt;ITenantExportContributor, YourContributor&gt;()</c> in <c>ConfigureServices</c>.
/// </summary>
/// <remarks>
/// The host resolves every registration in a scope opened for the tenant being exported. An export runs
/// in slices, and a contributor may be called more than once for one export, so it writes each entry
/// once: it asks <see cref="ITenantExportWriter.Has"/> before it writes, and stops and answers false
/// when <see cref="ITenantExportWriter.ShouldPause"/> is true. The host calls it again after a pause
/// and a retry, and an entry already written is not written twice. No registration by default.
/// </remarks>
public interface ITenantExportContributor
{
    /// <summary>The name its progress is kept under, for example <c>files</c>.</summary>
    string Name { get; }

    /// <summary>
    /// Writes the module's entries for <paramref name="tenantSlug"/>. Returns true when everything is
    /// written and false when it stopped because the slice was used up.
    /// </summary>
    Task<bool> WriteAsync(ITenantExportWriter writer, string tenantSlug, CancellationToken cancellationToken);

    /// <summary>
    /// About how many bytes <see cref="WriteAsync"/> will write for the tenant, so a request that would pass the
    /// size limit is refused before any work starts. A contributor that cannot tell answers 0, which is the default.
    /// </summary>
    Task<long> EstimateBytesAsync(string tenantSlug, CancellationToken cancellationToken) => Task.FromResult(0L);
}

/// <summary>Where a contributor puts its entries. The archive is the host's to build.</summary>
public interface ITenantExportWriter
{
    /// <summary>True when the slice is used up. A contributor stops at the next entry boundary and answers false.</summary>
    bool ShouldPause { get; }

    /// <summary>Whether the entry was written completely by an earlier call.</summary>
    bool Has(string entryName);

    /// <summary>
    /// Writes one entry. The name is a relative path with forward slashes, for example <c>files/{id}</c>,
    /// and has no empty, <c>.</c> or <c>..</c> segment, no backslash, no drive and no control character:
    /// anything else is refused. An entry that fails halfway is not kept.
    /// </summary>
    Task WriteAsync(string entryName, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken);

    /// <summary>Records something the contributor could not write, such as a file whose bytes are gone, so the manifest names it.</summary>
    void NoteMissing(string entryName);
}
