using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MyBarakoService;

/// <summary>What the verifier made of a delivery.</summary>
public enum DeliveryCheck
{
    Ok,
    MissingHeader,
    BadTimestamp,
    OutsideWindow,
    BadSignature,
}

/// <summary>
/// Checks a delivery from barakoCMS, the way <c>docs/webhooks.md</c> ("Verifying a delivery")
/// specifies it. The signature is <c>sha256=</c> and the lowercase hex HMAC-SHA256, keyed with the
/// shared secret, over <c>"{timestamp}.{body}"</c>, where the body is the exact bytes received.
/// </summary>
/// <remarks>
/// This lives in the service's own source on purpose: it is forty lines, there is no package to
/// take a dependency on, and a service that wants a different rule (a shorter window, a second
/// secret during rotation) edits it in place.
/// </remarks>
public static class DeliveryVerifier
{
    public const string SignatureHeader = "X-Barako-Signature";
    public const string TimestampHeader = "X-Barako-Timestamp";
    public const string DeliveryHeader = "X-Barako-Delivery";

    /// <summary>The window the docs recipe uses: a timestamp more than this far from now is refused.</summary>
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromSeconds(300);

    public static string Sign(string secret, long unixSeconds, ReadOnlySpan<byte> body) =>
        Sign(secret, unixSeconds.ToString(CultureInfo.InvariantCulture), body);

    /// <summary>Signs with the timestamp text exactly as it is sent, which is what a receiver verifies against.</summary>
    public static string Sign(string secret, string timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var material = new byte[prefix.Length + body.Length];
        prefix.CopyTo(material, 0);
        body.CopyTo(material.AsSpan(prefix.Length));

        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), material);
        return "sha256=" + Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// The timestamp is judged first, then the signature, as in the docs. The comparison takes the
    /// same time wherever the two values differ.
    /// </summary>
    public static DeliveryCheck Verify(
        string secret, string? timestamp, string? signature, ReadOnlySpan<byte> body, DateTimeOffset now, TimeSpan tolerance)
    {
        if (string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(signature)) return DeliveryCheck.MissingHeader;

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return DeliveryCheck.BadTimestamp;

        // Compared as seconds, so a value near long.MaxValue cannot overflow a DateTimeOffset.
        var skew = Math.Abs(now.ToUnixTimeSeconds() - seconds);
        if (skew > tolerance.TotalSeconds) return DeliveryCheck.OutsideWindow;

        // The timestamp string as it arrived is what was signed, not its parsed value.
        var expected = Sign(secret, timestamp, body);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signature))
            ? DeliveryCheck.Ok
            : DeliveryCheck.BadSignature;
    }
}
