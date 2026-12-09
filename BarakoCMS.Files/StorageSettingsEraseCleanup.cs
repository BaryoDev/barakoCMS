using barakoCMS.Modules;

namespace BarakoCMS.Files;

/// <summary>
/// Drops the cached copy of an erased tenant's storage settings, after the document that holds them is
/// gone, so a tenant made later under the same handle does not read them.
/// </summary>
internal sealed class StorageSettingsEraseCleanup(BarakoCMS.Files.Storage.FileStorageResolver storage) : ITenantEraseCleanup
{
    public string Name => "file storage settings cache";

    public Task<int> CleanUpAsync(string tenantSlug, int batchSize, CancellationToken cancellationToken)
    {
        storage.Forget();
        return Task.FromResult(0);
    }
}
