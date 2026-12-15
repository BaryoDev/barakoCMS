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
/// <item>JSON web tokens, and the value after <c>Bearer</c> or <c>Basic</c> up to a space or quote.</item>
/// <item>Every query string value, and the user and password in a URL, plain, with escaped slashes or
/// percent-encoded.</item>
/// <item>The value after a key named like a credential, from the same word list that decides which setting names are
/// hidden (password, pass, secret, token, key, auth (but not unauthorized), session, cookie, signature, otp, jwt,
/// dsn and more). A quoted string, an array, a cookie or authorization header goes whole;
/// <see cref="CredentialPairRule"/> has the rules.</item>
/// <item>Email addresses, and any unbroken run of 32 or more letters, digits, <c>-</c> or <c>_</c>
/// holding at least one letter and one digit.</item>
/// </list>
/// </remarks>
public static class CredentialRedaction
{
    public const string Mask = "[redacted]";

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    // One list of credential words for both rules: setting names (IsCredentialName) and keys in text. Each counts
    // anywhere in a name.
    private const string Words =
        @"pass|pwd|secret|token|key|hmac|salt|cert|pfx|jwt|sas|session|cookie|signature|otp|cvv|csrf|credential|bearer|dsn|connection[_\s-]?string|pincode";

    // Short words that would match inside ordinary ones (spinning, inside, design), so they count only as a whole
    // part of a name: alone, next to a separator, or as a camel-case part.
    private static readonly string[] ShortWords = ["pin", "pw", "sid", "sig"];

    private static readonly string ShortLower = string.Join("|", ShortWords);

    private static readonly string ShortTitle =
        string.Join("|", ShortWords.Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

    private static readonly string ShortUpper = string.Join("|", ShortWords.Select(w => w.ToUpperInvariant()));

    // Keys in text. "auth" counts except after "un", so Unauthorized and Unauthenticated keep the reason that
    // follows them.
    private static readonly string CredentialNames =
        $@"(?:[\w-]*(?:{Words})[\w-]*|[\w-]*(?<!un)auth[\w-]*|(?:[\w-]*[_-])?(?:{ShortLower})(?:[_-][\w-]*)?"
        + $@"|[\w-]*?(?-i:(?<=[a-z])(?:{ShortTitle})(?![a-z])|(?:{ShortUpper})(?![A-Za-z]))[\w-]*)";

    // Not \b: in JSON-escaped text a \n, \r or \t before the token ends in a word character.
    private const string TokenStart = @"(?:(?<![A-Za-z0-9_])|(?<=\\[nrt]))";

    // The signature is optional, so a token cut after its claims still goes.
    private static readonly Regex Jwt = new(
        TokenStart + @"eyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}(?:\.[A-Za-z0-9_-]*)?", Options, Timeout);

    // The value runs to the next space or quote, whatever it holds and however short.
    private static readonly Regex AuthScheme = new(
        TokenStart + @"(bearer|basic)\s+([^\s""']+)", Options, Timeout);

    // The user and password after a scheme written plainly or with escaped slashes. The user may be empty, and the
    // password runs to the last @ before a space, so one holding @, / or a quote goes whole.
    private static readonly Regex UrlUserInfo = new(
        @":\\?/\\?/([^\s/:]*(?::\S*)?)@", Options, Timeout);

    // The same, percent-encoded.
    private static readonly Regex EncodedUrlUserInfo = new(
        @"%3A%2F%2F([^\s&]*)%40", Options, Timeout);

    // The mask is one unit of a query value, so a value that is only the mask is replaced by itself.
    private static readonly Regex QueryValue = new(
        @"([?&][^=&#\s""'<>]+=)((?:\[redacted\]|[^&#\s""'<>\]])*)", Options, Timeout);

    private static readonly CredentialPairRule CredentialPairs = PairRule(CredentialNames);

    private static readonly Regex Email = new(
        @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", Options, Timeout);

    private static readonly Regex OpaqueRun = new(
        @"(?<![A-Za-z0-9_-])(?=[A-Za-z0-9_-]{32})(?=[A-Za-z_-]*[0-9])(?=[0-9_-]*[A-Za-z])[A-Za-z0-9_-]{32,}", Options, Timeout);

    // Matched against one segment of a key at a time, with the same words as CredentialNames. Wider on purpose: it
    // counts auth after "un" too, since a key that is shown by mistake is a leak and a key that is hidden by mistake
    // is an inconvenience. The `$` in `^(?:pin|pw|sid|sig)$` stays: it also matching "pin\n" redacts more, which is
    // the safe side.
    private static readonly Regex CredentialSegment = new(
        $@"{Words}|auth|^(?:{ShortLower})$|[_./\s-](?:{ShortLower})(?![a-z])|(?:{ShortLower})[_./\s-]"
        + $@"|(?-i:(?:^|(?<=[a-z]))(?:{ShortTitle})(?![a-z])|(?:{ShortUpper})(?![A-Za-z]))",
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
                || EncodedUrlUserInfo.IsMatch(value)
                || CredentialPairs.HasKey(value)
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
    public static string? RedactCredentials(string? text) => RedactCredentials(text, CredentialPairs);

    /// <summary>
    /// Applies the rules for tokens, URLs and the values after the keys <paramref name="pairs"/> knows, which are
    /// the credential names and any a caller added with <see cref="PairRuleFor"/>.
    /// </summary>
    public static string? RedactCredentials(string? text, CredentialPairRule pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        try
        {
            // Every rule reads the text as it was written, and what each would mask is merged before anything is
            // replaced: a rule that rewrote the text first could hide what another rule would have found.
            var ranges = pairs.Ranges(text);
            AddMatches(ranges, Jwt, text, 0);
            AddMatches(ranges, AuthScheme, text, 2);
            AddMatches(ranges, UrlUserInfo, text, 1);
            AddMatches(ranges, EncodedUrlUserInfo, text, 1);
            AddMatches(ranges, QueryValue, text, 2);
            return CredentialPairRule.MaskRanges(text, ranges);
        }
        catch (RegexMatchTimeoutException)
        {
            // Text built to make a rule slow is not text worth keeping.
            return Mask;
        }
    }

    private static void AddMatches(List<(int Start, int End)> ranges, Regex rule, string text, int group)
    {
        for (var m = rule.Match(text); m.Success; m = m.NextMatch())
        {
            var g = m.Groups[group];
            if (g.Length > 0)
            {
                ranges.Add((g.Index, g.Index + g.Length));
            }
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
    /// The rule for credential-named values, with <paramref name="names"/> added as keys too. For a caller with names
    /// of its own, such as fields a tenant marked Sensitive. Pass it to <see cref="RedactCredentials(string?, CredentialPairRule)"/>.
    /// </summary>
    public static CredentialPairRule PairRuleFor(IEnumerable<string> names)
    {
        var escaped = Escaped(names);
        return escaped.Count == 0
            ? CredentialPairs
            : PairRule($"(?:{CredentialNames}|{string.Join("|", escaped)})");
    }

    /// <summary>
    /// A rule that masks everything after the first of <paramref name="names"/> used as a key, or null when there are
    /// none. Group 1 is the key and its separator.
    /// </summary>
    [Obsolete("A regular expression cannot tell where every value ends, so this one masks to the end of the text. Use PairRuleFor. Removal planned for barakoCMS 7.0.")]
    public static Regex? PairFor(IEnumerable<string> names)
    {
        var escaped = Escaped(names);
        return escaped.Count == 0
            ? null
            : new Regex($@"({KeyPattern($"(?:{string.Join("|", escaped)})")})[\s\S]+", Options, Timeout);
    }

    private static List<string> Escaped(IEnumerable<string> names) => names
        .Where(n => !string.IsNullOrWhiteSpace(n))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(Regex.Escape)
        .ToList();

    private static CredentialPairRule PairRule(string keys) =>
        new(new Regex(KeyPattern(keys), Options, Timeout), Timeout);

    // The key may be quoted, plainly or escaped any number of times, and is followed by : or =. The value is not
    // part of the pattern: CredentialPairRule reads it.
    private static string KeyPattern(string keys) =>
        $@"(?:\\*[""'])?\b{keys}\b(?:\\*[""'])?\s*[:=]\s*";
}
