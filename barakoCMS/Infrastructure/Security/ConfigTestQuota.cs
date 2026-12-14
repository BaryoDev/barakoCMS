using System.Security.Claims;
using System.Threading.RateLimiting;

namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// The calls a user may make in a minute that run the test cases of a configuration, counted in one place for every way
/// of asking: <c>POST /api/config/test</c>, which the rate limiter counts as it enters, and an apply or an install that
/// requires the cases, which counts here when it is about to run them.
/// </summary>
/// <remarks>
/// The bucket is the one the <see cref="RateLimitSetup.ConfigTestPolicy"/> policy names for the user, so a user who has used
/// the route's calls has none left for an apply that requires the cases, and the other way round.
/// </remarks>
internal sealed class ConfigTestQuota : IDisposable
{
    private static readonly NamedRateLimit Policy = new(
        RateLimitSetup.ConfigTestPolicy, RateLimitSetup.ConfigTest, RateLimitPartitionBy.User);

    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(
        key => RateLimitPartition.GetFixedWindowLimiter(key, _ => RateLimitSetup.Options(RateLimitSetup.ConfigTest)));

    /// <summary>Takes one call from the bucket of <paramref name="user"/>. The caller disposes the lease.</summary>
    public ValueTask<RateLimitLease> AcquireAsync(ClaimsPrincipal user, CancellationToken ct) =>
        _limiter.AcquireAsync(RateLimitAfterAuthentication.PolicyKey(Policy, user), 1, ct);

    public void Dispose() => _limiter.Dispose();
}
