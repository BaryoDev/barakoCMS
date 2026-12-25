using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace barakoCMS.Infrastructure.Caching;

/// <summary>
/// The output cache store, refusing an answer whose tags were evicted while it was being made.
/// </summary>
/// <remarks>
/// The output cache stores a response after the endpoint has read its data, with no look at what was
/// evicted in between. The tags are only known by then, so each one is compared here with the stamp
/// the read took when it began. A store registered after <c>AddBarakoCMS</c> replaces this one and has
/// no such check.
/// </remarks>
internal sealed class DeliveryOutputCacheStore(
    IOutputCacheStore inner,
    DeliveryEvictions evictions,
    IHttpContextAccessor accessor) : IOutputCacheStore, IDisposable, IAsyncDisposable
{
    /// <summary>Puts this in front of the registered store, when the delivery cache is on.</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<DeliveryEvictions>();
        var registered = services.Last(d => d.ServiceType == typeof(IOutputCacheStore) && !d.IsKeyedService);
        services.Remove(registered);
        services.AddSingleton<IOutputCacheStore>(provider =>
        {
            var store = registered.ImplementationInstance is IOutputCacheStore hosts
                ? LeftToTheHost(hosts)
                : (IOutputCacheStore)(registered.ImplementationFactory?.Invoke(provider)
                    ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!));

            return provider.GetRequiredService<IOptions<DeliveryResponseCacheOptions>>().Value.Enabled
                ? new DeliveryOutputCacheStore(
                    store,
                    provider.GetRequiredService<DeliveryEvictions>(),
                    provider.GetRequiredService<IHttpContextAccessor>())
                : store;
        });
    }

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
        inner.GetAsync(key, cancellationToken);

    public async ValueTask SetAsync(
        string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken)
    {
        if (tags is null || accessor.HttpContext?.Items[typeof(DeliveryRead)] is not DeliveryRead read)
        {
            await inner.SetAsync(key, value, tags, validFor, cancellationToken);
            return;
        }

        // Not stored, so it cannot replace the answer a later read has already put there.
        if (evictions.EvictedSince(tags, read) is not null)
            return;

        try
        {
            await inner.SetAsync(key, value, tags, validFor, cancellationToken);
        }
        finally
        {
            // An eviction between the check and the store missed this entry, so it is taken back.
            if (evictions.EvictedSince(tags, read) is { } tag)
                await inner.EvictByTagAsync(tag, CancellationToken.None);
        }
    }

    public async ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
    {
        // Before, so a store that is under way sees it. After, so a read that began while entries
        // were still being removed counts as one from before.
        evictions.Mark(tag);
        try
        {
            await inner.EvictByTagAsync(tag, cancellationToken);
        }
        finally
        {
            evictions.Mark(tag);
        }
    }

    public void Dispose() => (inner as IDisposable)?.Dispose();

    public async ValueTask DisposeAsync()
    {
        if (inner is IAsyncDisposable disposable)
            await disposable.DisposeAsync();
        else
            Dispose();
    }

    // The container disposes what a factory returns, and never disposed an instance the host registered.
    private static IOutputCacheStore LeftToTheHost(IOutputCacheStore store) =>
        store is IDisposable or IAsyncDisposable ? new NotOwned(store) : store;

    // A buffer store behind this is written through the byte array call.
    private sealed class NotOwned(IOutputCacheStore inner) : IOutputCacheStore
    {
        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
            inner.GetAsync(key, cancellationToken);

        public ValueTask SetAsync(
            string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken) =>
            inner.SetAsync(key, value, tags, validFor, cancellationToken);

        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken) =>
            inner.EvictByTagAsync(tag, cancellationToken);
    }
}
