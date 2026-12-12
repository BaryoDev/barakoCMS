using System.Collections.Concurrent;

namespace barakoCMS.Features.Screens;

/// <summary>
/// How many runs of each tile source are still going after they ran past the source's time limit, by source and tenant and by
/// source on the host.
/// </summary>
/// <remarks>
/// A source that ignores its token (or never ends) leaves its task behind when the caller is answered at the limit. The
/// fetch's place under the fetch caps is given back then, so one dead source cannot queue every other tile, but each task left
/// behind holds a scope, a token and perhaps a thread. A tenant with <see cref="ScreenLimits.TileSourceStraysPerTenant"/> of
/// them for a source is not served that source until one ends, and when the host holds
/// <see cref="ScreenLimits.TileSourceStraysPerHost"/> for a source, no tenant is. So one tenant's dead endpoint stops that
/// tenant first, and the host still has a hard bound. Other sources and tiles over saved queries are not touched.
/// </remarks>
internal sealed class ScreenTileStrays
{
    private static readonly long WarnEveryMilliseconds = 60_000;

    private readonly ConcurrentDictionary<string, int> _host = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Source, string Tenant), int> _tenant = new();
    private readonly ConcurrentDictionary<string, long> _warned = new(StringComparer.Ordinal);

    /// <summary>Told the source and its new count on the host each time one changes. For a test that waits for a stray to end.</summary>
    internal event Action<string, int>? Changed;

    /// <summary>Runs of the source still going, on the host.</summary>
    public int Count(string source) => _host.GetValueOrDefault(source);

    /// <summary>Runs of the source still going for the tenant.</summary>
    public int Count(string source, string tenant) => _tenant.GetValueOrDefault((source, tenant));

    public bool Full(string source, string tenant) =>
        Count(source, tenant) >= ScreenLimits.TileSourceStraysPerTenant || Count(source) >= ScreenLimits.TileSourceStraysPerHost;

    /// <summary>The record of one run, which counts once it goes past the limit and counts off when it ends, in whichever order those come.</summary>
    public Stray Begin(string source, string tenant) => new(this, source, tenant);

    /// <summary>True the first time it is asked for a source in a minute, so the log names a refused source once a minute.</summary>
    public bool ShouldWarn(string source)
    {
        var now = Environment.TickCount64;
        var due = false;
        _warned.AddOrUpdate(
            source,
            _ =>
            {
                due = true;
                return now;
            },
            (_, last) =>
            {
                due = now - last >= WarnEveryMilliseconds;
                return due ? now : last;
            });
        return due;
    }

    private void Change(string source, string tenant, int by)
    {
        _tenant.AddOrUpdate((source, tenant), by, (_, held) => held + by);
        var now = _host.AddOrUpdate(source, by, (_, held) => held + by);
        Changed?.Invoke(source, now);
    }

    /// <summary>
    /// One run. The flag and the count change together under a lock, so a run that ends while it is being counted is either
    /// counted and counted off, or never counted, and the count cannot be left raised by a run that is gone.
    /// </summary>
    internal sealed class Stray(ScreenTileStrays owner, string source, string tenant)
    {
        private readonly object _gate = new();
        private bool _counted;
        private bool _ended;

        /// <summary>The run is past its limit and still going. Does nothing once it has ended or is counted.</summary>
        public void GaveUp()
        {
            lock (_gate)
            {
                if (_ended || _counted)
                {
                    return;
                }

                _counted = true;
                owner.Change(source, tenant, 1);
            }
        }

        /// <summary>The run has ended. Counts it off when it was counted.</summary>
        public void Ended()
        {
            lock (_gate)
            {
                _ended = true;
                if (_counted)
                {
                    _counted = false;
                    owner.Change(source, tenant, -1);
                }
            }
        }
    }
}
