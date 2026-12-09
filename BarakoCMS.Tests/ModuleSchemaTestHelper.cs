using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Modules;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests;

/// <summary>
/// Registers a module's schema the way production does, through <see cref="IModuleSchema"/>.
/// </summary>
/// <remarks>
/// Tests used to call <c>module.ConfigureMarten(opts)</c> directly, which bypasses the ownership
/// check. Going through the same guarded surface means a module that starts reaching into core's
/// schema fails in the tests too, rather than only in production.
/// </remarks>
internal static class ModuleSchemaTestHelper
{
    /// <summary>
    /// For a store no host reads the tenant declarations of: they go to a registry nobody keeps.
    /// </summary>
    public static void ConfigureVia(IBarakoModule module, StoreOptions options) =>
        module.ConfigureSchema(new ModuleSchema(options, module, new TenantDocumentCatalog()));

    public static void ConfigureVia(IBarakoModule module, StoreOptions options, TenantDocumentCatalog tenantDocuments) =>
        module.ConfigureSchema(new ModuleSchema(options, module, tenantDocuments));

    /// <summary>
    /// Registers a module's schema on a host built by hand, with the host's own tenant document
    /// registry, as the host does for a module it loads. Without it the host's walker would not know
    /// the module's documents.
    /// </summary>
    public static void ConfigureOnHost(IServiceCollection services, IBarakoModule module) =>
        services.ConfigureMarten((sp, options) =>
            ConfigureVia(module, options, sp.GetRequiredService<TenantDocumentCatalog>()));
}
