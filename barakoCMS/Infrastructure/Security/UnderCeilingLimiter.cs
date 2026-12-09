using System.Threading.RateLimiting;

namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// A limiter that takes a permit from its own window and from a shared ceiling, and takes neither
/// when the ceiling has none left.
/// </summary>
/// <remarks>
/// <para>
/// The ceiling is probed first with a zero permit request, so a caller refused by the ceiling spends
/// nothing from its own window. That matters because the rate limiting middleware calls
/// <c>AttemptAcquire</c> and, when that fails, <c>AcquireAsync</c> on the same limiter: a permit taken
/// before the ceiling answered would be taken twice for one refused request.
/// </para>
/// <para>
/// After the probe the caller's own window is spent before the ceiling, so a caller that keeps
/// retrying past its own limit never uses up the ceiling for everyone else under it. A permit taken
/// between the probe and the ceiling's answer cannot be given back, which only costs the caller one
/// attempt when another caller took the last ceiling permit in that instant.
/// </para>
/// <para>
/// The own window does not replenish itself. This is a <see cref="ReplenishingRateLimiter"/> that is
/// not auto replenishing, so the partitioned limiter that holds it replenishes it with the others and
/// drops it, timer free, once it is idle. The ceiling is shared and is not disposed here.
/// </para>
/// </remarks>
internal sealed class UnderCeilingLimiter(ReplenishingRateLimiter own, RateLimiter ceiling) : ReplenishingRateLimiter
{
    public override TimeSpan? IdleDuration => own.IdleDuration;

    public override bool IsAutoReplenishing => false;

    public override TimeSpan ReplenishmentPeriod => own.ReplenishmentPeriod;

    public override bool TryReplenish() => own.TryReplenish();

    public override RateLimiterStatistics? GetStatistics() => own.GetStatistics();

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        var probe = ceiling.AttemptAcquire(0);
        if (!probe.IsAcquired)
        {
            return probe;
        }

        var first = own.AttemptAcquire(permitCount);
        return first.IsAcquired ? Second(first, ceiling.AttemptAcquire(permitCount)) : first;
    }

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
    {
        var probe = ceiling.AttemptAcquire(0);
        if (!probe.IsAcquired)
        {
            return probe;
        }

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
