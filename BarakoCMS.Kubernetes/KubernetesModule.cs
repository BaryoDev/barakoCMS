using barakoCMS.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Kubernetes;

/// <summary>
/// Cluster status for the monitoring surface. Enable it with:
/// <code>services.AddBarakoCMS(config, m =&gt; m.Add(new KubernetesModule()));</code>
///
/// It serves <c>GET /api/monitoring/k8s</c> to callers holding <c>view_monitoring</c>, the same
/// capability the other monitoring routes ask for, so core needs no new capability to grant.
/// Whether it talks to the cluster is still the <c>Kubernetes__Enabled</c> setting, which an
/// administrator can change at run time through <c>POST /api/settings</c>.
/// </summary>
public sealed class KubernetesModule : IBarakoModule
{
    public string Name => "Kubernetes";

    public string? PackageId => "BarakoCMS.Kubernetes";

    public string? PackageVersion => ModuleMetadata.VersionOf(GetType());

    public int HttpContractVersion => 1;

    public string? Category => ModuleCategory.Platform;

    public string? Description => "Kubernetes cluster status";

    public string? Glyph => "cube";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
        services.AddSingleton<IKubernetesMonitorService, KubernetesMonitorService>();
}
