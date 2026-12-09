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
/// session cannot see another's rows, so the other tenants are summed one session each.
/// </param>
internal sealed record SheetBudget(long PerTenantBytes, long PerDeploymentBytes, IConfiguration Configuration)
{
    public static SheetBudget From(IConfiguration configuration) => new(
        ImportLimits.MaxStoredSheetBytesPerTenant(configuration),
        ImportLimits.MaxStoredSheetBytes(configuration),
        configuration);
}
