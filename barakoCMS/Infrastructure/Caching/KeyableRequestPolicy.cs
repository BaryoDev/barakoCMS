using System.Buffers;
using System.Globalization;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Primitives;

namespace barakoCMS.Infrastructure.Caching;

/// <summary>Requests that cannot be keyed skip the output cache.</summary>
/// <remarks>
/// The output cache makes no key for a request that holds one of its two separator characters in
/// anything it keys on. The key is built after the policies and none of them can read it, so this
/// applies the framework's test to the vary rules. It has to run after every policy that sets them.
/// </remarks>
internal sealed class KeyableRequestPolicy : IOutputCachePolicy
{
    private static readonly SearchValues<char> Separators = SearchValues.Create("\u001e\u001f");

    public ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        SkipIfUnkeyable(context);
        return ValueTask.CompletedTask;
    }

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellation) =>
        ValueTask.CompletedTask;

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellation) =>
        ValueTask.CompletedTask;

    public static void SkipIfUnkeyable(OutputCacheContext context)
    {
        if (context.EnableOutputCaching && !CanBeKeyed(context.HttpContext.Request, context.CacheVaryByRules))
            context.EnableOutputCaching = false;
    }

    private static bool CanBeKeyed(HttpRequest request, CacheVaryByRules rules) =>
        Clean(request.PathBase.Value)
        && Clean(request.Path.Value)
        && rules.HeaderNames.All(name => CleanAll(request.Headers[name ?? string.Empty]))
        && QueryIsClean(request.Query, rules.QueryKeys)
        && rules.RouteValueNames.All(name =>
            Clean(Convert.ToString(request.RouteValues[name ?? string.Empty], CultureInfo.InvariantCulture)))
        && rules.VaryByValues.All(pair => Clean(pair.Key) && Clean(pair.Value));

    // "*" keys on every query key the request sent. Named keys come from the code, so only their values count.
    private static bool QueryIsClean(IQueryCollection query, StringValues keys) =>
        keys is ["*"]
            ? query.All(pair => Clean(pair.Key) && CleanAll(pair.Value))
            : keys.All(key => CleanAll(query[key ?? string.Empty]));

    private static bool CleanAll(StringValues values) => values.All(Clean);

    private static bool Clean(string? value) => value is null || !value.AsSpan().ContainsAny(Separators);
}
