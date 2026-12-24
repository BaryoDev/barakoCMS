using System.Buffers;
using System.Globalization;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Primitives;

namespace barakoCMS.Infrastructure.Caching;

/// <summary>Requests that cannot be keyed skip the output cache.</summary>
/// <remarks>
/// The output cache cannot key every request. This applies the framework's test to the vary rules,
/// after every policy that sets them. It also skips a query string that the key would not tell apart
/// from another one.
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
        Clean(rules.CacheKeyPrefix)
        && Clean(request.PathBase.Value)
        && Clean(request.Path.Value)
        && rules.HeaderNames.All(name => ValuesAreClean(request.Headers[name ?? string.Empty]))
        && QueryIsClean(request.Query, rules.QueryKeys)
        && rules.RouteValueNames.All(name =>
            Clean(Convert.ToString(request.RouteValues[name ?? string.Empty], CultureInfo.InvariantCulture)))
        && rules.VaryByValues.All(pair => Clean(pair.Key) && Clean(pair.Value));

    // "*" keys on every query key the request sent. Named keys come from the code, so only their values count.
    private static bool QueryIsClean(IQueryCollection query, StringValues keys) =>
        keys is ["*"]
            ? query.All(pair => NameIsClean(pair.Key) && ValuesAreClean(pair.Value))
            : keys.All(key => ValuesAreClean(query[key ?? string.Empty]));

    // The key holds a query name upper-cased one char at a time, then "=", with nothing escaped.
    private static bool NameIsClean(string name) =>
        Clean(name) && name.All(letter => letter != '=' && UpperIsTheSameLetter(letter));

    private static bool UpperIsTheSameLetter(char letter)
    {
        var upper = char.ToUpperInvariant(letter);
        return new ReadOnlySpan<char>(in letter)
            .Equals(new ReadOnlySpan<char>(in upper), StringComparison.OrdinalIgnoreCase);
    }

    // Building the key sorts the request's own values in place, so the endpoint would read them in another
    // order, and the key is the same for both orders. Only values already sent sorted get through.
    private static bool ValuesAreClean(StringValues values) =>
        CleanAll(values) && (values.Count < 2 || values.SequenceEqual(values.Order(StringComparer.Ordinal)));

    private static bool CleanAll(StringValues values) => values.All(Clean);

    private static bool Clean(string? value) => value is null || !value.AsSpan().ContainsAny(Separators);
}
