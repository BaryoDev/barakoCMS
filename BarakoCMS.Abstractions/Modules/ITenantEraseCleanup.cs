namespace barakoCMS.Modules;

/// <summary>
/// Work a module does when a tenant is erased, for what the tenant's rows cannot say: a value kept in a
/// table the module owns that is not the tenant's, such as a tenant list on a shared row. Register one
/// with <c>services.AddScoped&lt;ITenantEraseCleanup, YourCleanup&gt;()</c> in <c>ConfigureServices</c>.
/// </summary>
/// <remarks>
/// The host resolves every registration in a scope opened for the tenant being erased and calls each one,
/// after the tenant's rows are removed, until it answers zero. It may be called again after a crash or a
/// second erase, so it removes what is there and answers zero when nothing is left. It is told the slug
/// and nothing else, and it counts what it removed under <see cref="Name"/> in the erase's counts.
///
/// The host also calls every registration when it cleans up a scratch tenant (a short lived tenant it makes
/// to run something in isolation, see <c>ScratchTenants</c>), after each run and from a janitor, in a scope for
/// that tenant. The slug it is told then has an underscore in it, so it is not a tenant handle and no tenant
/// ever had it. Do not validate it as a handle and throw: a throw leaves the scratch tenant uncleaned and
/// it is tried again every pass. A cleanup that finds nothing under the slug answers zero, which is what
/// one that works on rows in the tenant's partition does anyway. A cleanup that acts outside the database
/// (a call to another service, a file on disk, a cache shared by every tenant) runs once for each scratch
/// run and should do nothing for a slug that passes <c>ScratchTenants.IsScratch</c>.
/// </remarks>
public interface ITenantEraseCleanup
{
    /// <summary>The name its count is kept under, for example <c>feature flag tenant lists</c>.</summary>
    string Name { get; }

    /// <summary>
    /// Removes up to <paramref name="batchSize"/> things that name the tenant, and answers how many it
    /// removed. Zero means none is left.
    /// </summary>
    Task<int> CleanUpAsync(string tenantSlug, int batchSize, CancellationToken cancellationToken);
}
