using System.Threading.RateLimiting;

namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// A limiter that takes a permit from its own window first and from a shared ceiling second.
/// </summary>
/// <remarks>
/// The order matters: a caller already refused by its own window never reaches the ceiling, so a
/// caller that keeps retrying cannot use up the ceiling for everyone else under it. The ceiling is
/// shared and is not disposed here.
/// </remarks>
internal sealed class UnderCeilingLimiter(RateLimiter own, RateLimiter ceiling) : RateLimiter
{
    public override TimeSpan? IdleDuration => own.IdleDuration;

    public override RateLimiterStatistics? GetStatistics() => own.GetStatistics();

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        var first = own.AttemptAcquire(permitCount);
        return first.IsAcquired ? Second(first, ceiling.AttemptAcquire(permitCount)) : first;
    }

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
    {
        var first = await own.AcquireAsync(permitCount, cancellationToken);
        return first.IsAcquired ? Second(first, await ceiling.AcquireAsync(permitCount, cancellationToken)) : first;
    }

    private static RateLimitLease Second(RateLimitLease first, RateLimitLease second)
    {
        if (second.IsAcquired)
        {
            return first;
        }

        first.Dispose();
        return second;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            own.Dispose();
        }
    }

    protected override ValueTask DisposeAsyncCore() => own.DisposeAsync();
}
