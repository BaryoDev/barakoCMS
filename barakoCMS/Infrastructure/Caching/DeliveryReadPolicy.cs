using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace barakoCMS.Infrastructure.Caching;

/// <summary>
/// Notes a cached read before it loads anything, for <see cref="DeliveryOutputCacheStore"/>, and
/// keeps it from taking an answer made before the last eviction.
/// </summary>
/// <remarks>
/// A route with its own output cache policy adds this to it. <see cref="DeliveryResponseCachePolicy"/>
/// calls <see cref="Note"/> itself.
/// </remarks>
internal sealed class DeliveryReadPolicy : IOutputCachePolicy
{
    public static void Note(OutputCacheContext context)
    {
        var http = context.HttpContext;
        var evictions = http.RequestServices.GetRequiredService<DeliveryEvictions>();
        var read = evictions.Begin(DeliveryCache.TenantTag(DeliveryCache.TenantOf(http)));
        http.Items[typeof(DeliveryRead)] = read;
        http.Response.OnCompleted(() =>
        {
            evictions.End(read);
            return Task.CompletedTask;
        });

        if (read.MayShare)
            return;

        // A read from before the last eviction is still running. Its answer, waited for or briefly
        // stored, must not reach this one.
        context.AllowLocking = false;

        // only-if-cached gets its 504 from the lookup, so that one looks under a key nothing is in.
        if (http.Request.GetTypedHeaders().CacheControl?.OnlyIfCached == true)
            context.CacheVaryByRules.VaryByValues["unshared"] = Guid.NewGuid().ToString("N");
        else
            context.AllowCacheLookup = false;
    }

    public ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        var options = context.HttpContext.RequestServices.GetRequiredService<IOptions<DeliveryResponseCacheOptions>>();
        if (context.EnableOutputCaching && options.Value.Enabled)
            Note(context);

        return ValueTask.CompletedTask;
    }

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellation) =>
        ValueTask.CompletedTask;

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellation) =>
        ValueTask.CompletedTask;
}
