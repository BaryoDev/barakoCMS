using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Infrastructure.Multitenancy;

internal static class ScratchTenantServices
{
    /// <summary>
    /// Registers the scratch tenant run, its cleaner and its janitor. The settings are read here, so a value
    /// outside its range stops the host at start. With no run ever started, the janitor reads an empty ledger.
    /// </summary>
    public static void Add(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(ScratchOptions.From(configuration));
        services.AddSingleton<ScratchCleaner>();
        services.AddSingleton<ScratchTenantRun>();
        services.AddHostedService<ScratchTenantJanitor>();
    }
}
