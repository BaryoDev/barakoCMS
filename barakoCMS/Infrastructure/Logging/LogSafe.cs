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
    /// so that segment is written as <c>{id}</c> and the tenant is kept. The token of an action link is the
    /// credential for one transition, so it is written as <c>{token}</c>. Anything else is <see cref="Value"/>.
    /// </summary>
    /// <remarks>
    /// This covers this application's own log lines. A reverse proxy's access log still holds the whole
    /// path, so an operator treats it like any other secret in a URL.
    /// </remarks>
    public static string Path(string? path) => Value(MaskSecrets(path));

    private const string CallbackPrefix = "/api/workflow-callbacks/";

    private const string ActionLinkPrefix = "/api/public/action-links/";

    /// <summary>
    /// The path with a callback address's id and an action link's token masked. A path with neither is returned as it
    /// came, the same string.
    /// </summary>
    public static string? MaskSecrets(string? path) => MaskActionLink(MaskCallback(path));

    /// <summary>
    /// The path with the token of an action link written as <c>{token}</c> and the route in lower case, whatever
    /// comes before the route kept. A path with no action link is returned as it came, the same string.
    /// </summary>
    public static string? MaskActionLink(string? path)
    {
        if (path is null)
        {
            return null;
        }

        var at = path.AsSpan().IndexOf(ActionLinkPrefix, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? path : string.Concat(path.AsSpan(0, at), ActionLinkPrefix, "{token}");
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
