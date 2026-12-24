using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Tenants.TenantDocuments;

internal static class TenantDocumentServices
{
    /// <summary>
    /// Registers the list of where a tenant's data lives, with the core's own answers already in it.
    /// The store's options read the same instance when a module declares its documents, so the list
    /// is complete by the time anything asks for it. The one route that reaches it is the tenant erase.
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
        services.AddSingleton<barakoCMS.Features.Tenants.Erase.TenantEraser>();
        services.AddSingleton<barakoCMS.Features.Tenants.Exports.TenantExportRunner>();
        services.AddSingleton<barakoCMS.Features.Tenants.Exports.TenantExportService>();
        services.AddHostedService<barakoCMS.Features.Tenants.Exports.TenantExportSweepService>();
        services.AddSingleton<barakoCMS.Features.Tenants.Imports.ITenantImportWriter, barakoCMS.Features.Tenants.Imports.TenantImportRowWriter>();
        services.AddSingleton<barakoCMS.Features.Tenants.Imports.TenantImportFileHost>();
        services.AddSingleton<barakoCMS.Features.Tenants.Imports.TenantImportRunner>();
        services.AddSingleton<barakoCMS.Features.Tenants.Imports.TenantImportService>();
        services.AddSingleton<barakoCMS.Features.Tenants.Imports.Start.TenantImportStarter>();
        services.AddScoped<ITenantEraseCleanup, barakoCMS.Features.Tenants.Exports.TenantExportEraseCleanup>();
        services.AddScoped<ITenantEraseCleanup, barakoCMS.Features.Tenants.Erase.ListCountsEraseCleanup>();
        services.AddScoped<ITenantEraseCleanup, barakoCMS.Features.Tenants.Erase.SearchSignaturesEraseCleanup>();
        barakoCMS.Infrastructure.Multitenancy.ScratchTenantServices.Add(services, configuration);
    }

    /// <summary>Records the libraries discovery left out, so a count can say its list does not cover them.</summary>
    public static void AddSkipped(
        IServiceCollection services,
        IEnumerable<UnloadableModuleAssembly> unloadable,
        IEnumerable<System.Reflection.Assembly> unmarked) =>
        services.AddSingleton(new SkippedModuleLibraries(
            [.. unloadable.Select(u => u.Assembly).Concat(unmarked).Select(a => a.GetName().Name ?? a.FullName ?? "unknown").Distinct()]));
}
