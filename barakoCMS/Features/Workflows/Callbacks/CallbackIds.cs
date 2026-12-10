using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using barakoCMS.Infrastructure.Security;

namespace barakoCMS.Features.Workflows.Callbacks;

/// <summary>The id of a one-time callback address: how it is made, written, checked and stored.</summary>
/// <remarks>
/// The id is 32 random bytes in base64url, 43 characters. Only its SHA-256 is stored, as lower case hex,
/// and the hash of the text is taken, so two spellings of one id cannot both open the same wait. The id
/// is never stored, logged or returned, and it is compared by its hash in a fixed time.
///
/// A step that leaves the sending to the outbox cannot hold the id until it is sent, so its id is
/// derived instead of drawn: an HMAC-SHA256, under a key made from the deployment's secret key ring, of
/// the tenant, the run, the step and a random nonce. The nonce is stored with the message and opens
/// nothing without the key. The nonce is 16 random bytes and the id it leads to is 32 bytes, so the id
/// is shaped like any other id.
/// </remarks>
internal static class CallbackIds
{
    /// <summary>The route, without the tenant and the id.</summary>
    public const string RoutePrefix = "/api/workflow-callbacks";

    public const int IdBytes = 32;

    /// <summary>Characters in the base64url text of <see cref="IdBytes"/> bytes.</summary>
    public const int IdLength = 43;

    /// <summary>Characters in a hash as hex.</summary>
    public const int HashLength = 64;

    /// <summary>The longest tenant handle the route accepts.</summary>
    public const int MaxTenantLength = 63;

    public static string NewId() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(IdBytes));

    /// <summary>What the derivation of an id is bound to, and the purpose its keys are made for.</summary>
    public const string DerivationContext = "barako.callback.v1";

    public const int NonceBytes = 16;

    public static string NewNonce() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(NonceBytes));

    /// <summary>
    /// The id a nonce gives under each key of the ring, the current key's first. The tenant is the one the
    /// message carries, so a message of one tenant cannot give the id of a run of another.
    /// </summary>
    public static IEnumerable<string> Derive(KeyRing ring, string tenant, Guid runId, int ordinal, string nonce)
    {
        var material = Encoding.UTF8.GetBytes(
            $"{DerivationContext}|{tenant}|{runId}|{ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{nonce}");

        foreach (var key in ring.DerivedKeys(DerivationContext))
        {
            yield return Base64Url.EncodeToString(HMACSHA256.HashData(key, material));
        }
    }

    public static string Hash(string id) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    /// <summary>Whether the text can be an id: exactly <see cref="IdLength"/> base64url characters, and nothing else.</summary>
    public static bool LooksLikeId(string? text)
    {
        if (text is null || text.Length != IdLength) return false;

        foreach (var c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) return false;
        }

        return true;
    }

    /// <summary>Whether the text can be a tenant handle: letters, digits, hyphens and underscores, within the bound.</summary>
    public static bool LooksLikeTenant(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxTenantLength) return false;

        foreach (var c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) return false;
        }

        return true;
    }

    /// <summary>Whether two hashes are the same, in a time that does not depend on where they differ.</summary>
    public static bool SameHash(string? stored, string computed) =>
        stored is { Length: HashLength }
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(stored), Encoding.ASCII.GetBytes(computed));

    public static string UrlFor(string baseUrl, string tenantSlug, string id) => $"{RouteFor(baseUrl, tenantSlug)}/{id}";

    /// <summary>The address up to the id.</summary>
    public static string RouteFor(string baseUrl, string tenantSlug) =>
        $"{baseUrl.TrimEnd('/')}{RoutePrefix}/{Uri.EscapeDataString(tenantSlug)}";
}
