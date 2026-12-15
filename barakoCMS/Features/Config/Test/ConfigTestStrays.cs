namespace barakoCMS.Features.Config.Test;

/// <summary>
/// Calls of module kinds that core stopped waiting for and that are still going, by tenant and on the host. A call that
/// blocks its thread cannot be stopped, so what core can do is not start more of them once a tenant or the host has too many:
/// the same cap tile sources have.
/// </summary>
internal sealed class ConfigTestStrays
{
    /// <summary>Calls still going after core stopped waiting, for one tenant, before no more are started for it.</summary>
    public const int PerTenant = 4;

    /// <summary>The same for the whole host.</summary>
    public const int PerHost = 16;

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _tenants = new(StringComparer.Ordinal);
    private int _host;

    /// <summary>Calls still going for the tenant.</summary>
    public int Count(string tenant)
    {
        lock (_gate)
        {
            return _tenants.GetValueOrDefault(tenant);
        }
    }

    /// <summary>Calls still going on the host.</summary>
    public int Count()
    {
        lock (_gate)
        {
            return _host;
        }
    }

    /// <summary>True when the tenant or the host has as many as it may.</summary>
    public bool Full(string tenant)
    {
        lock (_gate)
        {
            return _tenants.GetValueOrDefault(tenant) >= PerTenant || _host >= PerHost;
        }
    }

    /// <summary>
    /// Core stopped waiting for <paramref name="call"/>: it counts until it ends. A call that has ended by now is not counted, and one
    /// that ends later is counted off, in whichever order the two come.
    /// </summary>
    public void GaveUp(string tenant, Task call)
    {
        lock (_gate)
        {
            if (call.IsCompleted)
            {
                return;
            }

            _tenants[tenant] = _tenants.GetValueOrDefault(tenant) + 1;
            _host++;
        }

        _ = call.ContinueWith(
            _ =>
            {
                lock (_gate)
                {
                    _tenants[tenant] = _tenants.GetValueOrDefault(tenant) - 1;
                    _host--;
                }
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
