using System.Threading.RateLimiting;

namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// How many dashboard tile fetches run at once: a few for each user (fixed) and a larger number for the whole host (<see cref="TileHostCaps"/>), each with a
/// short queue. A fetch past a queue is refused.
/// </summary>
/// <remarks>
/// A fetch takes its place for the user first and the host second, and holds both until the route has answered. Whatever
/// ends the fetch gives them back: an answer, an exception, or the caller leaving while it still waits.
/// </remarks>
internal sealed class TileRuns : IDisposable
{
    private const string UserKeyPrefix = "user|";
    private const string HostKey = "host";

    private readonly PartitionedRateLimiter<string> _limiter;

    public TileRuns(TileHostCaps host)
    {
        _limiter = PartitionedRateLimiter.Create<string, string>(key =>
            key == HostKey
                ? RateLimitPartition.GetConcurrencyLimiter(key, _ => Options(host.Running, host.Waiting))
                : RateLimitPartition.GetConcurrencyLimiter(key, _ => Options(RateLimitSetup.ScreenTileUserRunning, RateLimitSetup.ScreenTileUserWaiting)));
    }

    /// <summary>The place of one fetch. When <see cref="IsAcquired"/> is false, <see cref="Refusal"/> is the lease that was refused.</summary>
    internal sealed class Place(RateLimitLease? refusal, RateLimitLease? user, RateLimitLease? host) : IDisposable
    {
        public bool IsAcquired => user is not null;

        public RateLimitLease? Refusal => refusal;

        public void Dispose()
        {
            host?.Dispose();
            user?.Dispose();
        }
    }

    /// <summary>Waits for a place when a queue has room, and cancels the wait when <paramref name="ct"/> does.</summary>
    public async Task<Place> EnterAsync(string userBucket, CancellationToken ct)
    {
        var user = await _limiter.AcquireAsync(UserKeyPrefix + userBucket, 1, ct);
        if (!user.IsAcquired)
        {
            return new Place(user, null, null);
        }

        RateLimitLease host;
        try
        {
            host = await _limiter.AcquireAsync(HostKey, 1, ct);
        }
        catch
        {
            user.Dispose();
            throw;
        }

        if (!host.IsAcquired)
        {
            user.Dispose();
            return new Place(host, null, null);
        }

        return new Place(null, user, host);
    }

    public void Dispose() => _limiter.Dispose();

    private static ConcurrencyLimiterOptions Options(int running, int waiting) => new()
    {
        PermitLimit = running,
        QueueLimit = waiting,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    };
}
