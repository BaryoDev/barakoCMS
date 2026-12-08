using barakoCMS.Infrastructure.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Tenants.TenantDocuments;

internal static class TenantDocumentServices
{
    /// <summary>
    /// Registers the list of where a tenant's data lives, with the core's own answers already in it.
    /// The store's options read the same instance when a module declares its documents, so the list
    /// is complete by the time anything asks for it. No route reaches it.
    /// </summary>
    public static void Add(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(_ =>
        {
            var catalog = new TenantDocumentCatalog();
            CoreTenantDocuments.Declare(catalog, WolverineJobs.IsEnabled(configuration));
            return catalog;
        });
        services.AddSingleton<TenantDocumentWalker>();
    }
}
