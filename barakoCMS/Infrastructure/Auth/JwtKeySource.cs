using barakoCMS.Infrastructure.Security;

namespace barakoCMS.Infrastructure.Auth;

/// <summary>
/// The one place the JWT signing key is read for minting and for validating a token, so both use
/// the same key and both refuse a weak one.
/// </summary>
/// <remarks>
/// The key is <c>JWT:Key</c> from the configuration given, else the <c>JWT__Key</c> environment
/// variable, with a blank value counting as unset, then <see cref="JwtKeyGuard.Validate"/>. The
/// variable is read once, when the host is registered, and kept on the host as a
/// <see cref="JwtKeyFallback"/>, so a later change to the process environment, or a second host
/// started with another one, never reaches this host. The configuration is read each time the key
/// is needed, so a key added to it after <c>AddBarakoCMS</c> ran is checked as well.
/// </remarks>
internal static class JwtKeySource
{
    /// <summary>
    /// The key as the bytes every token is signed and validated with. ASCII, because that is what
    /// bearer validation and every token shipped so far used. A non-ASCII character becomes
    /// <c>?</c>, so it must be read the same way everywhere or the two sides hold different keys.
    /// </summary>
    public static byte[] Bytes(string key) => System.Text.Encoding.ASCII.GetBytes(key);

    /// <summary>
    /// The configured key before any check, or null when none is set. <paramref name="fallback"/> is
    /// what the host registered for a blank <c>JWT:Key</c>.
    /// </summary>
    public static string? Read(IConfiguration config, JwtKeyFallback fallback)
    {
        var key = config["JWT:Key"];
        if (!string.IsNullOrWhiteSpace(key))
        {
            return key;
        }

        return string.IsNullOrWhiteSpace(fallback.Value) ? null : fallback.Value;
    }

    public static string Resolve(IConfiguration config, bool isDevelopment, JwtKeyFallback fallback)
    {
        return JwtKeyGuard.Validate(Read(config, fallback), isDevelopment);
    }
}

/// <summary>
/// The <c>JWT__Key</c> environment variable as it was when this host was registered, the key used
/// when the host's configuration holds a blank <c>JWT:Key</c>. One per host, in its own services.
/// </summary>
/// <remarks>
/// A class and not a record, and <see cref="ToString"/> prints the type name only, so a log line or
/// a failed assertion that formats it does not print the key.
/// </remarks>
internal sealed class JwtKeyFallback(string? value)
{
    /// <summary>No fallback: a host that was not given one, such as a minter built by hand.</summary>
    public static readonly JwtKeyFallback None = new(null);

    public string? Value { get; } = value;

    public override string ToString() => nameof(JwtKeyFallback);
}
