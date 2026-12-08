using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A host expires its own cached permission decisions and no other host's.
/// </summary>
/// <remarks>
/// The expiry sources used to be static, so a role change on one host evicted what every other host
/// in the process had cached. Two hosts on the fixture's database stand in for two processes.
/// </remarks>
[Collection("Integration2")]
public class HostOwnedPermissionExpiryTests(IntegrationTestFixture factory)
{
    private const string Capability = "content.read";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> NewHost(string name)
    {
        var host = factory.WithSetting("Probe:PermissionExpiry", name);
        _ = host.Services;
        return host;
    }

    private static string KeyFor(WebApplicationFactory<Program> host, Guid userId)
    {
        using var scope = host.Services.CreateScope();
        return $"cap:{scope.ServiceProvider.GetRequiredService<TenantContext>().Slug}:{userId}:{Capability}";
    }

    private static async Task CacheDecisionAsync(WebApplicationFactory<Program> host, Guid userId)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPermissionResolver>().HasCapabilityAsync(userId, Capability, Ct);
    }

    private static bool Cached(WebApplicationFactory<Program> host, Guid userId) =>
        host.Services.GetRequiredService<IMemoryCache>().TryGetValue(KeyFor(host, userId), out _);

    private static void Invalidate(WebApplicationFactory<Program> host, Action<IPermissionResolver> how)
    {
        using var scope = host.Services.CreateScope();
        how(scope.ServiceProvider.GetRequiredService<IPermissionResolver>());
    }

    private static PermissionExpiry ExpiryOf(WebApplicationFactory<Program> host)
    {
        using var scope = host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<PermissionExpiry>();
    }

    [Fact]
    public void Two_hosts_do_not_share_their_expiry_sources_and_a_host_shares_them_across_scopes()
    {
        var first = NewHost("first");
        var second = NewHost("second");

        ExpiryOf(first).Should().BeSameAs(ExpiryOf(first), "every scope of a host reaches one set of sources");
        ExpiryOf(first).Should().NotBeSameAs(ExpiryOf(second));
    }

    [Fact]
    public async Task Invalidating_every_permission_on_one_host_leaves_the_other_hosts_decisions_cached()
    {
        var first = NewHost("first");
        var second = NewHost("second");
        var userId = Guid.NewGuid();
        await CacheDecisionAsync(first, userId);
        await CacheDecisionAsync(second, userId);
        Cached(first, userId).Should().BeTrue("the control: the decision was cached");
        Cached(second, userId).Should().BeTrue("the control: the decision was cached");

        Invalidate(first, r => r.InvalidateAllPermissions());

        Cached(first, userId).Should().BeFalse("the host that invalidated lost its decision");
        Cached(second, userId).Should().BeTrue("another host's invalidation does not reach this one");
    }

    [Fact]
    public async Task Invalidating_one_user_on_one_host_leaves_the_other_hosts_decisions_cached()
    {
        var first = NewHost("first");
        var second = NewHost("second");
        var userId = Guid.NewGuid();
        await CacheDecisionAsync(first, userId);
        await CacheDecisionAsync(second, userId);

        Invalidate(first, r => r.InvalidateUserPermissions(userId));

        Cached(first, userId).Should().BeFalse("the host that invalidated lost its decision");
        Cached(second, userId).Should().BeTrue("another host's invalidation does not reach this one");
    }
}
