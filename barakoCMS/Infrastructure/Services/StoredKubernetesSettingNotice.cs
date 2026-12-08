using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// Logs, once per start, a cluster monitoring switch that was saved through the settings API on a
/// host that no longer loads the module.
/// </summary>
/// <remarks>
/// A 5.x host could turn the monitor on with a saved setting, which is a database row the startup
/// warning cannot see because it reads configuration before the database is reachable. Without this
/// the route answers 404 and nothing says why. The configuration case is already the startup
/// warning, so it is not repeated here.
/// </remarks>
internal sealed class StoredKubernetesSettingNotice(
    IDocumentStore store,
    IConfiguration config,
    IEnumerable<IBarakoModule> modules,
    ILogger<StoredKubernetesSettingNotice> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ReportAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check for a saved cluster monitoring switch");
        }
    }

    public async Task<bool> ReportAsync(CancellationToken ct)
    {
        if (KubernetesModuleCheck.IsLoaded(modules) || KubernetesModuleCheck.IsOn(config[KubernetesModuleCheck.EnabledSetting]))
            return false;

        await store.Storage.Database.EnsureStorageExistsAsync(typeof(SystemSetting), ct);

        await using var session = store.QuerySession();
        var stored = await session.Query<SystemSetting>()
            .FirstOrDefaultAsync(s => s.Key == KubernetesModuleCheck.StoredEnabledKey, ct);

        if (stored is null || !KubernetesModuleCheck.IsOn(stored.Value))
            return false;

        logger.LogWarning("{KubernetesModuleMissing}", KubernetesModuleCheck.Warning);
        return true;
    }
}
