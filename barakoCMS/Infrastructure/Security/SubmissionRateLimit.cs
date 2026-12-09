using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Microsoft.AspNetCore.RateLimiting;

namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// Counts anonymous submissions against the limit of the tenant they land in: today the registration
/// route, <see cref="RateLimitSetup.RegistrationPolicy"/>.
/// </summary>
/// <remarks>
/// <para>
/// The built-in limiter runs before tenant resolution, and a route names its policy once, at startup,
/// so a tenant's own limit cannot be chosen there. This runs after resolution and counts against the
/// tenant the endpoint writes to: the same <see cref="TenantContext"/> slug the sign-up policy is read
/// for. A caller can name any Active tenant, so a policy that does not govern where the account lands
/// (a tenant that is not Open) is never applied. The tenant's policy comes from the cached tenant map,
/// so a request costs no database read, and only an active registered tenant has one.
/// </para>
/// <para>
/// A tenant's policy applies only to a registration that joins that tenant, which is a tenant with
/// Open sign-up (the same decision <see cref="SignUpPolicy"/> makes, held in the cached tenant map). A
/// tenant with no policy, the default tenant, a tenant that is not active, one whose sign-up is not
/// Open, and one whose policy no longer names a usable limit (see <see cref="TenantSubmissionPolicy"/>)
/// are counted as before: <c>RateLimiting:Registration</c> per client address. The last is logged once and never an
/// error, so removing a policy from configuration cannot break registration.
/// </para>
/// <para>
/// A partition key names the tenant and the policy, so two tenants that name one policy do not share
/// a bucket. Counting per address behind a renderer uses the visitor the renderer forwards, by the same
/// check sign-in uses (<see cref="RateLimitSetup.TrustedVisitorIp"/>), and holds every visitor of one
/// tenant under <c>RateLimiting:Registration:Renderer</c>, so a leaked renderer key cannot spread
/// registrations over invented addresses past that ceiling. A visitor's own bucket is spent before the
/// ceiling, and a request the ceiling refuses takes nothing from the visitor's bucket.
/// </para>
/// </remarks>
internal sealed class SubmissionRateLimit
{
    private readonly RequestDelegate _next;
    private readonly RateLimitSettings _settings;
    private readonly byte[]? _rendererKeyHash;
    private readonly Dictionary<string, NamedRateLimit> _policies;
    private readonly ILogger<SubmissionRateLimit> _logger;
    private readonly PartitionedRateLimiter<Bucket> _limiter;
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

    public SubmissionRateLimit(
        RequestDelegate next, IConfiguration configuration, IHostApplicationLifetime lifetime, ILogger<SubmissionRateLimit> logger)
    {
        _next = next;
        _logger = logger;
        _settings = RateLimitSetup.Read(configuration);
        _rendererKeyHash = _settings.RendererKey is null ? null : RateLimitSetup.Hash(_settings.RendererKey);

        // A policy counted by user or API key needs a signed-in caller, and a sign-up has none.
        _policies = _settings.Policies
            .Where(policy => policy.PartitionBy == RateLimitPartitionBy.Ip)
            .ToDictionary(policy => policy.Name, StringComparer.Ordinal);

        var limiter = PartitionedRateLimiter.Create<Bucket, string>(bucket =>
            RateLimitPartition.GetFixedWindowLimiter(bucket.Key, _ => RateLimitSetup.Options(bucket.Window)));
        _limiter = limiter;

        // Stopped, not Stopping: a request still in flight while the host drains must not meet a
        // disposed limiter.
        lifetime.ApplicationStopped.Register(limiter.Dispose);
    }

    public async Task InvokeAsync(HttpContext context, TenantContext tenant, ITenantDomainSource domains)
    {
        var named = context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        if (!string.Equals(named, RateLimitSetup.RegistrationPolicy, StringComparison.Ordinal))
        {
            await _next(context);
            return;
        }

        var map = await domains.GetAsync(context.RequestAborted);
        var counting = CountFor(context, TenantSlugs.Normalise(tenant.Slug), map);

        // The probe and the two spends are separate calls, so a permit taken between them cannot be
        // given back. That only costs a caller one attempt when another caller takes the last one.
        if (counting.Ceiling is { } ceiling && !await Probe(context, ceiling))
        {
            return;
        }

        if (!await Acquire(context, counting.Own))
        {
            return;
        }

        if (counting.Ceiling is { } shared && !await Acquire(context, shared))
        {
            return;
        }

        await _next(context);
    }

    /// <summary>What a request is counted in: its own bucket, and the ceiling over it when it has one.</summary>
    internal readonly record struct Counting(Bucket Own, Bucket? Ceiling);

    internal readonly record struct Bucket(string Key, RateLimitWindow Window);

    internal Counting CountFor(HttpContext context, string slug, TenantDomainMap map)
    {
        var address = RateLimitSetup.ClientKey(context.Connection.RemoteIpAddress);

        var chosen = ChosenPolicy(slug, map);
        if (chosen is null)
        {
            return new Counting(new Bucket($"registration-{address}", _settings.Registration), null);
        }

        var (policy, partition) = chosen.Value;
        var prefix = $"registration|{slug}|{policy.Name}";
        if (partition == TenantSubmissionPartition.Tenant)
        {
            return new Counting(new Bucket($"{prefix}|tenant", policy.Window), null);
        }

        if (RateLimitSetup.TrustedVisitorIp(context, _rendererKeyHash) is { } visitor)
        {
            var key = RateLimitSetup.ClientKey(System.Net.IPAddress.Parse(visitor));
            return new Counting(
                new Bucket($"{prefix}|visitor|{key}", policy.Window),
                new Bucket($"registration|{slug}|renderer", _settings.RegistrationRenderer));
        }

        return new Counting(new Bucket($"{prefix}|{address}", policy.Window), null);
    }

    private (NamedRateLimit Policy, TenantSubmissionPartition Partition)? ChosenPolicy(string slug, TenantDomainMap map)
    {
        if (map.SubmissionOf(slug) is not { RateLimit: { } name } stored)
        {
            return null;
        }

        if (_policies.TryGetValue(name, out var policy))
        {
            return (policy, stored.Partition);
        }

        if (_warned.TryAdd($"{slug}|{name}", 0))
        {
            _logger.LogWarning(
                "Tenant {Tenant} names the submission rate limit {RateLimit}, which is not a policy under {Section}:Policies "
              + "that counts by IP. Registration for it uses the registration limit until the setting or the policy is fixed.",
                LogSafe.Text(slug), LogSafe.Text(name), RateLimitSetup.Section);
        }

        return null;
    }

    /// <summary>
    /// Whether the bucket has a permit left, taking none. AcquireAsync with zero permits would wait
    /// for the next window instead of answering, so this is an attempt.
    /// </summary>
    private async Task<bool> Probe(HttpContext context, Bucket bucket)
    {
        using var lease = _limiter.AttemptAcquire(bucket, 0);
        if (lease.IsAcquired)
        {
            return true;
        }

        await RateLimitSetup.Reject(context, lease, context.RequestAborted);
        return false;
    }

    private async Task<bool> Acquire(HttpContext context, Bucket bucket)
    {
        using var lease = await _limiter.AcquireAsync(bucket, 1, context.RequestAborted);
        if (lease.IsAcquired)
        {
            return true;
        }

        await RateLimitSetup.Reject(context, lease, context.RequestAborted);
        return false;
    }
}
