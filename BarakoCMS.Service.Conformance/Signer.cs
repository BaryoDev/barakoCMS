using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BarakoCMS.Service.Conformance;

/// <summary>
/// Signs a delivery the way a Publish step does (docs/webhooks.md, "Verifying a delivery"). It is a copy
/// of core's, kept apart on purpose: a service needs no barakoCMS package to be checked. A test in the
/// barakoCMS repository fails when core's recipe or header names stop matching this one.
/// </summary>
internal static class Signer
{
    public const string SignatureHeader = "X-Barako-Signature";
    public const string TimestampHeader = "X-Barako-Timestamp";
    public const string DeliveryHeader = "X-Barako-Delivery";
    public const string TenantHeader = "X-Barako-Tenant";
    public const string TopicHeader = "X-Barako-Topic";
    public const string MessageTypeHeader = "X-Barako-Message-Type";
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary><c>sha256=</c> and the lowercase hex HMAC-SHA256, keyed with the secret, over <c>"{timestamp}.{body}"</c>.</summary>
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
}
