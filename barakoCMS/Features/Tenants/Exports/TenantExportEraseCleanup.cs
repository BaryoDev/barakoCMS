using barakoCMS.Modules;

namespace barakoCMS.Features.Tenants.Exports;

/// <summary>
/// Removes the tenant's export folder (finished archives and work files) when the tenant is erased. The job
/// records are rows of the tenant and go with the rest.
/// </summary>
internal sealed class TenantExportEraseCleanup(IConfiguration configuration) : ITenantEraseCleanup
{
    public string Name => "tenant export archives";

    public Task<int> CleanUpAsync(string tenantSlug, int batchSize, CancellationToken cancellationToken)
    {
        var options = TenantExportOptions.From(configuration);
        if (!options.Configured || !barakoCMS.Infrastructure.Multitenancy.TenantHandles.IsValidHandle(tenantSlug))
        {
            return Task.FromResult(0);
        }

        var folder = new TenantExportPaths(options.Directory!).TenantDirectory(tenantSlug);
        if (!Directory.Exists(folder))
        {
            return Task.FromResult(0);
        }

        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count();
        Directory.Delete(folder, recursive: true);
        return Task.FromResult(Math.Max(1, files));
    }
}
