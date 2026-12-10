using Microsoft.Extensions.Options;

namespace BarakoCMS.AI;

/// <summary>
/// Bounds how many semantic searches may be embedding or ranking in the database at once: a number per
/// tenant and a number for the whole process. A search that finds no place is refused at once. There is
/// no queue, so a refused search holds nothing, and the caller learns that before any model call is made.
/// </summary>
/// <remarks>
/// One per host process, so the numbers are per instance. The search rate limit already bounds how often
/// one client address may search, and this bounds how much work many addresses can stack on one tenant or
/// on the database pool. Tenants are kept apart by name, so one tenant at its number does not refuse another.
/// </remarks>
internal sealed class SemanticRankingGate(IOptions<AiOptions> options)
{
    private readonly int _perTenant = Math.Max(1, options.Value.SemanticSearchMaxConcurrentPerTenant);
    private readonly int _total = Math.Max(1, options.Value.SemanticSearchMaxConcurrent);
    private readonly object _sync = new();
    private readonly Dictionary<string, int> _byTenant = new(StringComparer.Ordinal);
    private int _held;

    /// <summary>Places held now, for the whole process.</summary>
    public int Held
    {
        get
        {
            lock (_sync)
            {
                return _held;
            }
        }
    }

    /// <summary>Places held now by one tenant.</summary>
    public int HeldBy(string tenant)
    {
        lock (_sync)
        {
            return _byTenant.GetValueOrDefault(tenant);
        }
    }

    /// <summary>A place for one search of <paramref name="tenant"/>, or null when the tenant or the process is at its number.</summary>
    public Place? TryEnter(string tenant)
    {
        lock (_sync)
        {
            var mine = _byTenant.GetValueOrDefault(tenant);
            if (_held >= _total || mine >= _perTenant)
            {
                return null;
            }

            _held++;
            _byTenant[tenant] = mine + 1;
        }

        return new Place(this, tenant);
    }

    private void Release(string tenant)
    {
        lock (_sync)
        {
            _held--;
            if (_byTenant.TryGetValue(tenant, out var mine) && mine > 1)
            {
                _byTenant[tenant] = mine - 1;
            }
            else
            {
                _byTenant.Remove(tenant);
            }
        }
    }

    /// <summary>One search's place. Disposing it gives the place back, once, however often it is called.</summary>
    internal sealed class Place : IDisposable
    {
        private SemanticRankingGate? _gate;
        private readonly string _tenant;

        internal Place(SemanticRankingGate gate, string tenant)
        {
            _gate = gate;
            _tenant = tenant;
        }

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release(_tenant);
    }
}
