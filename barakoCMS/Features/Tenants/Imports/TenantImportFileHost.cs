using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Infrastructure.Multitenancy;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// This host's file store, as an import asks for it: whether it can import files, and a scope for the handle whose file store
/// writes the handle's own files. The check route, the start and every run ask the same thing, so a plan names the files the same way
/// in all three.
/// </summary>
internal sealed class TenantImportFileHost(IServiceProvider services)
{
    /// <summary>True when this host stores files and its file store imports them. A host with no file store, or one that cannot, skips the files.</summary>
    public bool CanImport(string handle)
    {
        using var scope = Open(handle);
        return StoreOf(scope.ServiceProvider) is not null;
    }

    /// <summary>A scope bound to the handle, so the file store in it reads and writes the handle's partition and mints keys under its name.</summary>
    public IServiceScope Open(string handle) => services.CreateScopeForTenant(TenantScopes.TenantIdFor(handle));

    /// <summary>The scope's file store when it can import, else null.</summary>
    public static IFileStore? StoreOf(IServiceProvider scoped) =>
        TenantRowCleaner.FileStoreOf(scoped) is { CanImport: true } store ? store : null;
}
