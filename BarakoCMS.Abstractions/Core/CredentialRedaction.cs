using System.Text;
using System.Text.RegularExpressions;

namespace barakoCMS.Core;

/// <summary>
/// Strips credentials and identifiers from failure text before it is stored or sent on.
/// </summary>
/// <remarks>
/// <para>
/// The rules the diagnostics module applies to incident text, kept here so the core can apply them
/// where it stores an error: the core may not reference a module. Free text a provider wrote can
/// carry a URL with a token in it, a header, a form value or an address, and pattern rules cannot
/// know every secret, so they lean towards removing too much:
/// </para>
/// <list type="bullet">
/// <item>JSON web tokens, and the value after <c>Bearer</c> or <c>Basic</c>.</item>
/// <item>Every query string value, and the user and password in a URL.</item>
/// <item>The value after a key named like a credential (password, secret, token, api key, access
/// key, private key, auth (but not unauthorized), session, cookie, signature, otp).</item>
/// <item>Email addresses, and any unbroken run of 32 or more letters, digits, <c>-</c> or <c>_</c>
/// holding at least one letter and one digit.</item>
/// </list>
/// </remarks>
public static class CredentialRedaction
{
    public const string Mask = "[redacted]";

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    // "auth" matches as a substring (authKey, basicAuth, oauth) except after "un", so Unauthorized
    // and Unauthenticated keep the reason that follows them.
    private const string CredentialNames =
        @"(?:[\w-]*(?:password|passwd|pwd|secret|token|api[_\s-]?key|access[_\s-]?key|private[_\s-]?key|authorization|session|cookie|signature|otp)[\w-]*"
        + @"|[\w-]*(?<!un)auth[\w-]*)";

    // A value: a double-quoted string with escapes, an escaped-JSON string, a single-quoted string, an array
    // (all of it, strings in it included), or bare text up to a delimiter. An already-masked value is left alone,
    // and one inside bare text goes with the rest of it. A quote that is never closed
    // (text that was cut, or a value left open) runs to the end of the text, so what is after a ';' or a ','
    // inside it is not taken for the text that follows the value.
    private const string Value =
        @"(?!\[redacted\])(?:""(?:[^""\\]|\\[\s\S])*""|\\""(?:[^\\]|\\(?!""))*\\""|'[^']*'"
        + @"|\[(?:[^\]""\\]|""(?:[^""\\]|\\[\s\S])*(?:""|\\?\z))*(?:\]|\z)"
        + @"|""(?:[^""\\]|\\[\s\S])*\\?\z|\\""(?:[^\\]|\\(?!""))*\z|'[^']*\z|(?:\[redacted\]|[^,;&}\]\r\n])+)";

    private static readonly Regex Jwt = new(
        @"\beyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]*", Options, Timeout);

    private static readonly Regex AuthScheme = new(
        @"\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{6,}", Options, Timeout);

    private static readonly Regex UrlUserInfo = new(
        @"(://)[^/\s:@]+(:[^/\s@]*)?@", Options, Timeout);

    private static readonly Regex QueryValue = new(
        @"([?&][^=&#\s""'<>]+=)[^&#\s""'<>\]]*", Options, Timeout);

    private static readonly Regex CredentialPair = Pair(CredentialNames);

    // A Cookie or Set-Cookie header holds name=value pairs whose names no list can know, and values that may hold ';'
    // inside quotes, so the whole of its line is the value.
    private static readonly Regex CookieHeader = new(
        @"(\b(?:set-)?cookie[ \t]*:[ \t]*)[^\r\n]+", Options, Timeout);

    private static readonly Regex Email = new(
        @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", Options, Timeout);

    private static readonly Regex OpaqueRun = new(
        @"(?<![A-Za-z0-9_-])(?=[A-Za-z0-9_-]{32})(?=[A-Za-z_-]*[0-9])(?=[0-9_-]*[A-Za-z])[A-Za-z0-9_-]{32,}", Options, Timeout);

    // Matched against one segment of a key at a time. Wider than CredentialNames on purpose: a key
    // that is shown by mistake is a leak, a key that is hidden by mistake is an inconvenience.
    // The `$` in `^(?:pin|pw)$` stays: it also matching "pin\n" redacts more, which is the safe side.
    private static readonly Regex CredentialSegment = new(
        @"pass|pwd|secret|token|key|hmac|salt|cert|pfx|jwt|sas|auth|session|cookie|signature|otp|credential|bearer|dsn|connection[_\s-]?string|pincode|^(?:pin|pw)$|[_./\s-](?:pin|pw)(?![a-z])|(?:pin|pw)[_./\s-]|(?-i:(?:^|(?<=[a-z]))(?:Pin|Pw)(?![a-z])|(?:PIN|PW)(?![A-Za-z]))",
        Options, Timeout);

    /// <summary>
    /// True when a key or setting name reads like a credential. A path such as <c>Relay:Password</c>
    /// is split on <c>:</c> and counts when any segment does, so an ancestor like <c>Secrets</c> covers
    /// what is under it.
    /// </summary>
    public static bool IsCredentialName(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (!IsWellFormedUtf16(key))
        {
            return true;
        }

        try
        {
            return key.Normalize(NormalizationForm.FormKC).Split(':').Any(CredentialSegment.IsMatch);
        }
        catch (Exception e) when (e is RegexMatchTimeoutException or ArgumentException)
        {
            // A timeout, or text that is not valid Unicode (a lone surrogate): fail closed.
            return true;
        }
    }

    private static bool IsWellFormedUtf16(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when a value holds a credential: a token, an authorization scheme value, a URL with a
    /// user or password, a credential-named pair, or an opaque run. Text that makes a rule time out
    /// counts as holding one.
    /// </summary>
    public static bool ValueHoldsCredential(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        try
        {
            return Jwt.IsMatch(value)
                || AuthScheme.IsMatch(value)
                || UrlUserInfo.IsMatch(value)
                || CredentialPair.IsMatch(value)
                || OpaqueRun.IsMatch(value);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    /// <summary>Applies every rule. Null and empty pass through.</summary>
    public static string? Redact(string? text) =>
        RedactIdentifiers(RedactCredentials(text));

    /// <summary>Applies the rules for tokens, URLs and credential-named values.</summary>
    public static string? RedactCredentials(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        try
        {
            var s = text;
            s = Jwt.Replace(s, Mask);
            s = AuthScheme.Replace(s, m => $"{m.Groups[1].Value} {Mask}");
            s = UrlUserInfo.Replace(s, m => $"{m.Groups[1].Value}{Mask}@");
            s = QueryValue.Replace(s, m => m.Groups[1].Value + Mask);

            // Before the pairs: a pair whose value runs over the header's name (x-api-key: k1 Cookie: ...) would leave its pairs unmasked.
            s = CookieHeader.Replace(s, m => m.Groups[1].Value + Mask);
            return CredentialPair.Replace(s, m => m.Groups[1].Value + Mask);
        }
        catch (RegexMatchTimeoutException)
        {
            // Text built to make a rule slow is not text worth keeping.
            return Mask;
        }
    }

    /// <summary>Applies the rules for email addresses and opaque identifiers.</summary>
    public static string? RedactIdentifiers(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        try
        {
            return OpaqueRun.Replace(Email.Replace(text, Mask), Mask);
        }
        catch (RegexMatchTimeoutException)
        {
            return Mask;
        }
    }

    /// <summary>
    /// A rule that masks the value after any of <paramref name="names"/> used as a key, or null when
    /// there are none. For a caller with names of its own, such as fields a tenant marked Sensitive.
    /// </summary>
    public static Regex? PairFor(IEnumerable<string> names)
    {
        var escaped = names
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(Regex.Escape)
            .ToList();

        return escaped.Count == 0 ? null : Pair($"(?:{string.Join("|", escaped)})");
    }

    // The key may be quoted, plainly or JSON-escaped, and is followed by : or =.
    private static Regex Pair(string keys) => new(
        $@"((?:\\?[""'])?\b{keys}\b(?:\\?[""'])?\s*[:=](?>\s*)){Value}",
        Options, Timeout);
}
