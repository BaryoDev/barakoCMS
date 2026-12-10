using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace BarakoCMS.AI;

/// <summary>
/// Bounds how many semantic searches read the database at once after their embedding call: a number per
/// tenant and a number for the whole process, each off at 0. A search that finds no place waits for one, oldest
/// first, for at most <see cref="AiOptions.SemanticSearchQueueSeconds"/>, and is refused when the wait ends or the
/// queue is full.
/// </summary>
/// <remarks>
/// One per host process, so the numbers are per instance. A place is held only around the database reads of a
/// search, never across the embedding call, so a slow embedding server does not use places. The tenant permit
/// is taken first and the process permit second, under one deadline, so a tenant cannot fill the process queue
/// beyond its own number. The queue is four times the permits, and with a wait of 0 there is none. The key is
/// the tenant the host resolved, never text from the caller, so the partitions are bounded by the tenants that
/// exist, and an idle one is dropped by the platform after ten seconds.
/// </remarks>
internal sealed class SemanticRankingGate : IDisposable
{
    private const int QueueFactor = 4;

    private readonly int _perTenant;
    private readonly int _process;
    private readonly TimeSpan _wait;
    private readonly PartitionedRateLimiter<string>? _tenants;
    private readonly ConcurrencyLimiter? _processLimiter;

    public SemanticRankingGate(IOptions<AiOptions> options)
    {
        var o = options.Value;
        _perTenant = Math.Max(0, o.SemanticSearchMaxConcurrentPerTenant);
        _process = Math.Max(0, o.SemanticSearchMaxConcurrent);
        _wait = TimeSpan.FromSeconds(Math.Max(0, o.SemanticSearchQueueSeconds));

        if (_perTenant > 0)
        {
            _tenants = PartitionedRateLimiter.Create<string, string>(tenant =>
                RateLimitPartition.GetConcurrencyLimiter(tenant, _ => Limits(_perTenant)));
        }

        if (_process > 0)
        {
            _processLimiter = new ConcurrencyLimiter(Limits(_process));
        }
    }

    private int QueueLimit(int permits) => _wait > TimeSpan.Zero ? (int)Math.Min(int.MaxValue, (long)permits * QueueFactor) : 0;

    private ConcurrencyLimiterOptions Limits(int permits) => new()
    {
        PermitLimit = permits,
        QueueLimit = QueueLimit(permits),
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    };

    /// <summary>Places held now by one tenant, or 0 when the per tenant number is off.</summary>
    public int HeldBy(string tenant) =>
        _tenants?.GetStatistics(tenant) is { } s ? _perTenant - (int)s.CurrentAvailablePermits : 0;

    /// <summary>Places held now for the whole process, or 0 when the process number is off.</summary>
    public int Held => _processLimiter?.GetStatistics() is { } s ? _process - (int)s.CurrentAvailablePermits : 0;

    /// <summary>Searches waiting for a place of the tenant now.</summary>
    public int QueuedBy(string tenant) => _tenants?.GetStatistics(tenant) is { } s ? (int)s.CurrentQueuedCount : 0;

    /// <summary>Searches waiting for a process place now.</summary>
    public int Queued => _processLimiter?.GetStatistics() is { } s ? (int)s.CurrentQueuedCount : 0;

    /// <summary>
    /// True when a limit is on and, for the tenant or for the process, no place is free and the queue is already at
    /// its limit, so a search that asked now would be refused. Advisory: it reads the counts without taking
    /// anything, so a search that passes can still be refused later. It is false when both limits are off. Asking
    /// for a tenant that has no partition yet makes one, which the platform drops after ten seconds idle.
    /// </summary>
    public bool IsSaturated(string tenant)
    {
        try
        {
            return (_tenants is not null && Full(_tenants.GetStatistics(tenant), _perTenant))
                || (_processLimiter is not null && Full(_processLimiter.GetStatistics(), _process));
        }
        catch (ObjectDisposedException)
        {
            // The partition was dropped as idle between the fetch and the read: nothing is held in it.
            return false;
        }
    }

    private bool Full(RateLimiterStatistics? statistics, int permits) =>
        statistics is { CurrentAvailablePermits: <= 0 } && statistics.CurrentQueuedCount >= QueueLimit(permits);

    /// <summary>
    /// A place for one search of <paramref name="tenant"/>, or null when the queue is full or the wait ended. A
    /// client that leaves while it waits throws <see cref="OperationCanceledException"/>, which is not a refusal.
    /// </summary>
    public async Task<Place?> TryEnterAsync(string tenant, CancellationToken ct)
    {
        // Both limits off: nothing to wait for, so no timer and no linked token.
        if (_tenants is null && _processLimiter is null)
        {
            return new Place(null, null);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_wait > TimeSpan.Zero)
        {
            deadline.CancelAfter(_wait);
        }

        RateLimitLease? first = null;
        RateLimitLease? second = null;
        var done = false;
        try
        {
            if (_tenants is not null)
            {
                first = await AcquireTenantAsync(tenant, deadline.Token);
                if (!first.IsAcquired)
                {
                    return null;
                }
            }

            if (_processLimiter is not null)
            {
                second = await _processLimiter.AcquireAsync(1, deadline.Token);
                if (!second.IsAcquired)
                {
                    return null;
                }
            }

            done = true;
            return new Place(first, second);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            // The host is stopping and the limiters are gone: answered like a search with no place, not a 500.
            return null;
        }
        finally
        {
            if (!done)
            {
                second?.Dispose();
                first?.Dispose();
            }
        }
    }

    // A partition the platform removed as idle between the fetch and the acquire is disposed, and the
    // acquire on it throws. One more try finds or makes the partition again.
    private async Task<RateLimitLease> AcquireTenantAsync(string tenant, CancellationToken token)
    {
        try
        {
            return await _tenants!.AcquireAsync(tenant, 1, token);
        }
        catch (ObjectDisposedException)
        {
            return await _tenants!.AcquireAsync(tenant, 1, token);
        }
    }

    public void Dispose()
    {
        _tenants?.Dispose();
        _processLimiter?.Dispose();
    }

    /// <summary>One search's place, the two leases it holds. Disposing it gives both back, once, however often it is called.</summary>
    internal sealed class Place(RateLimitLease? tenant, RateLimitLease? process) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                process?.Dispose();
                tenant?.Dispose();
            }
        }
    }
}
