using System.Collections.Concurrent;
using barakoCMS.Infrastructure.Caching;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Public;

/// <summary>
/// The orders of a read and an eviction that a request cannot be held at: between the store's check
/// and its write, and while an eviction is still removing entries.
/// </summary>
public class DeliveryOutputCacheStoreTests
{
    private const string TenantTag = "t:site";
    private static readonly string[] Tags = [TenantTag, TenantTag + ":type:post"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Inner : IOutputCacheStore
    {
        public readonly ConcurrentDictionary<string, (byte[] Value, string[] Tags)> Entries = new();
        public Func<Task> BeforeSet = () => Task.CompletedTask;
        public Func<Task> BeforeEvict = () => Task.CompletedTask;

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Entries.TryGetValue(key, out var entry) ? entry.Value : null);

        public async ValueTask SetAsync(
            string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken)
        {
            await BeforeSet();
            Entries[key] = (value, tags ?? []);
        }

        public async ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
        {
            await BeforeEvict();
            foreach (var entry in Entries.Where(e => e.Value.Tags.Contains(tag)).ToList())
                Entries.TryRemove(entry.Key, out _);
        }
    }

    private sealed record Cache(Inner Inner, DeliveryEvictions Evictions, IHttpContextAccessor Accessor)
    {
        public DeliveryOutputCacheStore Store { get; } = new(Inner, Evictions, Accessor);

        public async Task SetAsync(DeliveryRead read, byte value)
        {
            var http = new DefaultHttpContext();
            http.Items[typeof(DeliveryRead)] = read;
            Accessor.HttpContext = http;
            await Store.SetAsync("key", [value], Tags, TimeSpan.FromMinutes(1), Ct);
        }

        public async Task<byte[]?> GetAsync() => await Store.GetAsync("key", Ct);
    }

    private static Cache NewCache() => new(new Inner(), new DeliveryEvictions(), new HttpContextAccessor());

    [Theory]
    [InlineData(TenantTag + ":type:post")]
    [InlineData(TenantTag)]
    public async Task An_eviction_between_the_check_and_the_store_takes_the_entry_back(string evicted)
    {
        var cache = NewCache();
        var read = cache.Evictions.Begin(TenantTag);
        cache.Inner.BeforeSet = async () => await cache.Store.EvictByTagAsync(evicted, Ct);

        await cache.SetAsync(read, 1);

        (await cache.GetAsync()).Should().BeNull();
    }

    [Fact]
    public async Task An_older_read_does_not_replace_what_a_newer_one_stored()
    {
        var cache = NewCache();
        var older = cache.Evictions.Begin(TenantTag);
        await cache.Store.EvictByTagAsync(Tags[1], Ct);
        var newer = cache.Evictions.Begin(TenantTag);

        await cache.SetAsync(newer, 2);
        await cache.SetAsync(older, 1);

        (await cache.GetAsync()).Should().Equal(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("only-if-cached")]
    public async Task A_read_is_not_answered_from_the_cache_while_an_older_one_is_running(string? cacheControl)
    {
        var cache = NewCache();
        using var services = new ServiceCollection().AddSingleton(cache.Evictions).BuildServiceProvider();
        cache.Evictions.Begin(DeliveryCache.TenantTag(barakoCMS.Models.Tenant.DefaultSlug));
        await cache.Store.EvictByTagAsync(DeliveryCache.TenantTag(barakoCMS.Models.Tenant.DefaultSlug), Ct);
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Headers.CacheControl = cacheControl;
        var context = new OutputCacheContext { HttpContext = http, AllowCacheLookup = true, AllowLocking = true };

        DeliveryReadPolicy.Note(context);

        context.AllowLocking.Should().BeFalse();
        // only-if-cached keeps its lookup, under a key of its own, so a miss is still a 504.
        context.AllowCacheLookup.Should().Be(cacheControl is not null);
        context.CacheVaryByRules.VaryByValues.ContainsKey("unshared").Should().Be(cacheControl is not null);
    }

    [Fact]
    public async Task A_read_does_not_share_while_one_that_began_during_the_removal_is_running()
    {
        var cache = NewCache();
        DeliveryRead? during = null;
        cache.Inner.BeforeEvict = () =>
        {
            during = cache.Evictions.Begin(TenantTag);
            return Task.CompletedTask;
        };

        await cache.Store.EvictByTagAsync(Tags[1], Ct);

        cache.Evictions.Begin(TenantTag).MayShare.Should().BeFalse();
        during.Should().NotBeNull();
        cache.Evictions.End(during!);
        cache.Evictions.Begin(TenantTag).MayShare.Should().BeTrue("nothing from before the eviction is left running");
    }
}
