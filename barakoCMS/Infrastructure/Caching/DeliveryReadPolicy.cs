using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace barakoCMS.Infrastructure.Caching;

/// <summary>
/// Notes a cached read before it loads anything, for <see cref="DeliveryOutputCacheStore"/>, and
/// keys it apart from answers that may be from before the last eviction.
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

        if (read.SharedSince is { } eviction)
            context.CacheVaryByRules.VaryByValues["since"] = eviction.ToString(CultureInfo.InvariantCulture);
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
