using Microsoft.Extensions.Configuration;

namespace BarakoCMS.Import;

/// <summary>
/// The byte limits on kept sheets, beside the count limits: what one tenant may hold, and what the
/// whole deployment may hold across tenants.
/// </summary>
/// <param name="PerTenantBytes"><c>Import:MaxStoredSheetBytesPerTenant</c>.</param>
/// <param name="PerDeploymentBytes"><c>Import:MaxStoredSheetBytes</c>.</param>
/// <param name="Configuration">
/// Read for how the deployment is summed: with Postgres enforcing the tenant filter, one tenant's
/// session cannot see another's rows, so the other tenants are summed one at a time on the
/// connection that holds the lock.
/// </param>
internal sealed record SheetBudget(long PerTenantBytes, long PerDeploymentBytes, IConfiguration Configuration)
{
    /// <summary>How long a keep waits for the tenant's or the deployment's lock before it gives up.</summary>
    public static readonly TimeSpan DefaultLockWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A keep that waits longer than this for a lock is not kept, and analyze answers the preview with
    /// no sheet id, as it does past a budget. It bounds how long a burst of analyzes holds connections
    /// behind one slow keep.
    /// </summary>
    public TimeSpan LockWait { get; init; } = DefaultLockWait;

    public static SheetBudget From(IConfiguration configuration) => new(
        ImportLimits.MaxStoredSheetBytesPerTenant(configuration),
        ImportLimits.MaxStoredSheetBytes(configuration),
        configuration);
}
