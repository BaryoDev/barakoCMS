namespace barakoCMS.Infrastructure.Logging;

/// <summary>
/// Makes a caller-supplied value safe to put in a log line.
/// </summary>
/// <remarks>
/// <para>
/// A request path, a tenant slug and a username are all written by whoever sent the request.
/// ASP.NET URL-decodes the path before anything reads it, so a request for <c>/a%0AFATAL%20bogus</c>
/// arrives as a value with a real newline in it. Written to a text sink that is one line per entry,
/// that value becomes two entries, the second one forged: an attacker chooses what the log appears
/// to say, which is the point of CWE-117.
/// </para>
/// <para>
/// Structured logging already helps, because the value travels as a property rather than being
/// concatenated into the template, and a JSON sink escapes it. This does not rely on the sink: the
/// same code runs against a console in development and whatever an operator configures in
/// production, and the safe assumption is the plainest one.
/// </para>
/// <para>
/// Control characters become a single space rather than being dropped, so the value still reads as
/// the length it was, and the result is capped: a log line is not the place for an unbounded string.
/// </para>
/// </remarks>
internal static class LogSafe
{
    public const int MaxLength = 256;

    /// <summary>
    /// A request path, safe to log. The id in a workflow callback address is the credential for one send,
    /// so that segment is written as <c>{id}</c> and the tenant is kept. The rest of a route that carries a
    /// credential, such as an action link's token, is written as a placeholder (<see cref="MaskSecrets"/>).
    /// Anything else is <see cref="Value"/>.
    /// </summary>
    /// <remarks>
    /// This covers this application's own log lines. A reverse proxy's access log still holds the whole
    /// path, so an operator treats it like any other secret in a URL.
    /// </remarks>
    public static string Path(string? path) => Value(MaskSecrets(path));

    private const string CallbackPrefix = barakoCMS.Features.Workflows.Callbacks.CallbackIds.RoutePrefix + "/";

    /// <summary>
    /// The path, or a path with its query, with every credential it can carry masked: a callback address's id, the
    /// rest of a <see cref="SecretRoutes.Tails"/> route, and the value of a query parameter whose name
    /// <see cref="Security.CredentialNames.IsQueryCredential"/> reads as a credential. On the realtime hub's route the hub's connection token, which its transport carries as the
    /// <c>id</c> query parameter, is masked too. A value with none of them is returned as it came, the same string.
    /// </summary>
    /// <param name="path">A path, a path with its query, or a query alone (as hosting logs it).</param>
    /// <param name="routeOfQuery">The path a query alone belongs to, when the caller has it, so the hub's parameter is known.</param>
    public static string? MaskSecrets(string? path, string? routeOfQuery = null)
    {
        if (path is null)
        {
            return null;
        }

        var q = path.IndexOf('?', StringComparison.Ordinal);
        var route = q < 0 ? path : path[..q];
        var safeRoute = MaskSecretRoute(MaskCallback(route)!);
        var query = q < 0 ? string.Empty : path[q..];
        var safeQuery = MaskQuery(query, IsHub(route.Length > 0 ? route : routeOfQuery));

        return ReferenceEquals(safeRoute, route) && ReferenceEquals(safeQuery, query)
            ? path
            : safeRoute + safeQuery;
    }

    /// <summary>Whether the path is the realtime hub's route or one under it, with any path base before it.</summary>
    private static bool IsHub(string? route)
    {
        if (string.IsNullOrEmpty(route))
        {
            return false;
        }

        var at = route.AsSpan().IndexOf(SecretRoutes.Hub, StringComparison.OrdinalIgnoreCase);
        var end = at + SecretRoutes.Hub.Length;
        return at >= 0 && (end == route.Length || route[end] == '/');
    }

    private static string MaskSecretRoute(string path)
    {
        foreach (var (prefix, placeholder) in SecretRoutes.Tails)
        {
            var at = path.AsSpan().IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
            {
                return string.Concat(path.AsSpan(0, at), prefix, placeholder);
            }
        }

        return path;
    }

    /// <summary>A query (<c>?a=b&amp;c=d</c>) with the value of each credential parameter masked, or the same string.</summary>
    private static string MaskQuery(string query, bool onHub)
    {
        if (query.Length < 2)
        {
            return query;
        }

        var pairs = query[1..].Split('&');
        var changed = false;
        for (var i = 0; i < pairs.Length; i++)
        {
            var eq = pairs[i].IndexOf('=', StringComparison.Ordinal);
            var name = Uri.UnescapeDataString((eq < 0 ? pairs[i] : pairs[i][..eq]).Replace('+', ' ')).Trim();
            if (eq >= 0 && (barakoCMS.Infrastructure.Security.CredentialNames.IsQueryCredential(name) || (onHub && SecretRoutes.HubQueryNames.Contains(name))))
            {
                pairs[i] = pairs[i][..eq] + "={secret}";
                changed = true;
            }
        }

        return changed ? "?" + string.Join('&', pairs) : query;
    }

    /// <summary>
    /// The path with the id of a callback address written as <c>{id}</c> and the route in lower case,
    /// whatever comes before the route kept. A path with no callback address is returned as it came,
    /// the same string, with no other change and no allocation.
    /// </summary>
    public static string? MaskCallback(string? path)
    {
        if (path is null) return null;

        var at = path.AsSpan().IndexOf(CallbackPrefix, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return path;

        var rest = path.AsSpan(at + CallbackPrefix.Length);
        var slash = rest.IndexOf('/');
        var tenant = slash < 0 ? string.Empty : rest[..slash].ToString() + "/";

        return string.Concat(path.AsSpan(0, at), CallbackPrefix, tenant, "{id}");
    }

    /// <summary>Strips control characters and caps the length.</summary>
    public static string Value(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var capped = value.Length > MaxLength ? value[..MaxLength] : value;
        Span<char> buffer = capped.Length <= 256 ? stackalloc char[capped.Length] : new char[capped.Length];
        for (var i = 0; i < capped.Length; i++)
        {
            var c = capped[i];
            buffer[i] = char.IsControl(c) ? ' ' : c;
        }

        var cleaned = new string(buffer);
        return value.Length > MaxLength ? cleaned + "..." : cleaned;
    }
}
