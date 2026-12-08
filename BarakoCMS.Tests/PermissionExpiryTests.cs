using barakoCMS.Infrastructure.Services;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace BarakoCMS.Tests;

public class PermissionExpiryTests
{
    [Fact]
    public void A_decision_registered_before_a_user_invalidation_is_expired_by_it()
    {
        var expiry = new PermissionExpiry();
        var userId = Guid.NewGuid();
        var options = new MemoryCacheEntryOptions();
        expiry.Register(options, userId);
        Assert.NotEmpty(options.ExpirationTokens);
        Assert.All(options.ExpirationTokens, t => Assert.False(t.HasChanged));

        expiry.Expire(userId);

        Assert.Contains(options.ExpirationTokens, t => t.HasChanged);
    }

    [Fact]
    public void A_decision_registered_before_a_global_invalidation_is_expired_by_it()
    {
        var expiry = new PermissionExpiry();
        var options = new MemoryCacheEntryOptions();
        expiry.Register(options, Guid.NewGuid());

        expiry.ExpireAll();

        Assert.Contains(options.ExpirationTokens, t => t.HasChanged);
    }

    [Fact]
    public void A_decision_registered_after_an_invalidation_is_not_expired_by_it()
    {
        var expiry = new PermissionExpiry();
        var userId = Guid.NewGuid();
        expiry.Expire(userId);
        expiry.ExpireAll();

        var options = new MemoryCacheEntryOptions();
        expiry.Register(options, userId);

        Assert.NotEmpty(options.ExpirationTokens);
        Assert.All(options.ExpirationTokens, t => Assert.False(t.HasChanged));
    }

    [Fact]
    public void Registering_while_another_thread_invalidates_never_throws()
    {
        var expiry = new PermissionExpiry();
        var users = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var registered = 0;

        var invalidators = Task.Run(() =>
        {
            for (var i = 0; i < 50_000; i++)
            {
                expiry.Expire(users[i % users.Length]);
                if (i % 7 == 0)
                {
                    expiry.ExpireAll();
                }
            }
        }, TestContext.Current.CancellationToken);

        Parallel.For(0, 200_000, i =>
        {
            expiry.Register(new MemoryCacheEntryOptions(), users[i % users.Length]);
            Interlocked.Increment(ref registered);
        });
        invalidators.GetAwaiter().GetResult();

        Assert.Equal(200_000, registered);
    }
}
