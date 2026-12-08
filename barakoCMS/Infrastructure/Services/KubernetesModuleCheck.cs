using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Modules;
using Serilog;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// Cluster monitoring is a module, not part of core. A host that still switches it on without the
/// module gets one warning at startup, and a request to store one of its settings is refused, so
/// the loss is never silent.
/// </summary>
internal static class KubernetesModuleCheck
{
    public const string ModuleName = "Kubernetes";

    public const string PackageId = "BarakoCMS.Kubernetes";

    public const string EnabledSetting = "Kubernetes:Enabled";

    public const string Warning =
        $"{EnabledSetting} is set, but the {PackageId} module is not loaded, so GET /api/monitoring/k8s is not served "
        + $"and no cluster is read. Add the {PackageId} package to the host, and if BarakoCMS:Modules:Enabled is set, "
        + $"list {ModuleName} in it. See docs/upgrading-to-6.0.md.";

    public static string RefusalFor(string key) =>
        $"'{key}' is a setting of the {PackageId} module, which is not loaded on this host, so saving it would change nothing. "
        + $"Add the {PackageId} package to the host, then save it again. See docs/upgrading-to-6.0.md.";

    /// <summary>The settings the module reads: <c>Kubernetes__Enabled</c> and any other <c>Kubernetes__</c> key.</summary>
    public static bool IsModuleSetting(string key) =>
        key.StartsWith("Kubernetes__", StringComparison.Ordinal)
        || key.StartsWith("Kubernetes:", StringComparison.Ordinal);

    /// <summary>An empty value or false, which leaves nothing running that the missing module would have run.</summary>
    public static bool TurnsOff(string? value) =>
        string.IsNullOrEmpty(value) || (bool.TryParse(value, out var on) && !on);

    public static bool IsLoaded(IEnumerable<IBarakoModule> running) =>
        running.Any(m => string.Equals(m.Name, ModuleName, StringComparison.Ordinal));

    /// <summary>The key a saved setting uses. The module reads this one through <c>IConfigurationService</c>.</summary>
    public const string StoredEnabledKey = "Kubernetes__Enabled";

    /// <summary>A value that is not a boolean is read as off, the way the monitor itself reads it.</summary>
    public static bool IsOn(string? value) => bool.TryParse(value, out var on) && on;

    public static void WarnIfMissing(IServiceCollection services, IConfiguration configuration)
    {
        if (!IsOn(configuration[EnabledSetting]))
            return;

        var running = services
            .Where(d => d.ServiceType == typeof(IBarakoModule))
            .Select(d => d.ImplementationInstance)
            .OfType<IBarakoModule>();

        if (!IsLoaded(running))
            Log.Warning("{KubernetesModuleMissing}", Warning);
    }
}
