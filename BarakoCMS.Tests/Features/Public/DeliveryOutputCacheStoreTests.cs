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
        public Func<Task> AfterEvict = () => Task.CompletedTask;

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
            await AfterEvict();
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
    public async Task A_read_beside_an_older_one_keeps_the_cache_under_a_key_of_its_own(string? cacheControl)
    {
        var cache = NewCache();
        using var services = new ServiceCollection().AddSingleton(cache.Evictions).BuildServiceProvider();
        var tenant = DeliveryCache.TenantTag(barakoCMS.Models.Tenant.DefaultSlug);

        OutputCacheContext Noted()
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Headers.CacheControl = cacheControl;
            var context = new OutputCacheContext { HttpContext = http, AllowCacheLookup = true, AllowLocking = true };
            DeliveryReadPolicy.Note(context);
            return context;
        }

        Noted().CacheVaryByRules.VaryByValues.Should().BeEmpty("nothing was evicted, so the key is the plain one");

        await cache.Store.EvictByTagAsync(tenant, Ct);
        var first = Noted();
        var second = Noted();

        first.AllowLocking.Should().BeTrue();
        first.AllowCacheLookup.Should().BeTrue();
        first.CacheVaryByRules.VaryByValues.Keys.Should().Equal("since");
        second.CacheVaryByRules.VaryByValues["since"].Should().Be(first.CacheVaryByRules.VaryByValues["since"]);
    }

    [Fact]
    public async Task Reads_share_a_key_only_when_they_began_after_the_same_eviction()
    {
        var cache = NewCache();
        var oldest = cache.Evictions.Begin(TenantTag);
        await cache.Store.EvictByTagAsync(Tags[1], Ct);
        var first = cache.Evictions.Begin(TenantTag);
        await cache.Store.EvictByTagAsync(Tags[1], Ct);
        var second = cache.Evictions.Begin(TenantTag);
        var third = cache.Evictions.Begin(TenantTag);

        second.SharedSince.Should().NotBeNull().And.NotBe(first.SharedSince);
        third.SharedSince.Should().Be(second.SharedSince);

        cache.Evictions.End(oldest);
        cache.Evictions.Begin(TenantTag).SharedSince.Should().Be(second.SharedSince,
            "the read between the two evictions is still running");
        cache.Evictions.End(first);
        cache.Evictions.Begin(TenantTag).SharedSince.Should().BeNull();
    }

    [Fact]
    public async Task The_plain_key_is_not_used_while_a_late_entry_is_being_taken_back()
    {
        var cache = NewCache();
        var read = cache.Evictions.Begin(TenantTag);
        var stillStored = false;
        DeliveryRead? during = null;
        cache.Inner.BeforeSet = async () =>
        {
            await cache.Store.EvictByTagAsync(Tags[1], Ct);
            // The next eviction is the store taking the late entry back.
            cache.Inner.BeforeEvict = () =>
            {
                stillStored = cache.Inner.Entries.ContainsKey("key");
                during = cache.Evictions.Begin(TenantTag);
                return Task.CompletedTask;
            };
        };

        await cache.SetAsync(read, 1);

        stillStored.Should().BeTrue("the control: the late entry is in the store at this point");
        during!.SharedSince.Should().NotBeNull();
    }

    [Fact]
    public async Task An_older_read_is_not_stored_while_the_eviction_is_still_removing()
    {
        var cache = NewCache();
        var older = cache.Evictions.Begin(TenantTag);
        var ran = false;
        cache.Inner.AfterEvict = async () =>
        {
            ran = true;
            await cache.SetAsync(older, 1);
        };

        await cache.Store.EvictByTagAsync(Tags[1], Ct);

        ran.Should().BeTrue("the control: the older read finished inside the eviction");
        (await cache.GetAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_read_is_kept_apart_while_one_that_began_during_the_removal_is_running()
    {
        var cache = NewCache();
        DeliveryRead? during = null;
        cache.Inner.BeforeEvict = () =>
        {
            during = cache.Evictions.Begin(TenantTag);
            return Task.CompletedTask;
        };

        await cache.Store.EvictByTagAsync(Tags[1], Ct);

        cache.Evictions.Begin(TenantTag).SharedSince.Should().NotBeNull();
        during.Should().NotBeNull();
        cache.Evictions.End(during!);
        cache.Evictions.Begin(TenantTag).SharedSince.Should().BeNull("nothing from before the eviction is left running");
    }

    private sealed class DisposableStore : IOutputCacheStore, IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
            ValueTask.FromResult<byte[]?>(null);

        public ValueTask SetAsync(
            string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_store_instance_the_host_registered_is_left_for_the_host_to_dispose(bool enabled)
    {
        var hosts = new DisposableStore();
        var services = new ServiceCollection();
        services.AddHttpContextAccessor();
        services.Configure<DeliveryResponseCacheOptions>(options => options.Enabled = enabled);
        services.AddSingleton<IOutputCacheStore>(hosts);
        DeliveryOutputCacheStore.Register(services);

        await using (var provider = services.BuildServiceProvider())
            provider.GetRequiredService<IOutputCacheStore>().Should().NotBeNull();

        hosts.Disposed.Should().BeFalse();
    }
}
