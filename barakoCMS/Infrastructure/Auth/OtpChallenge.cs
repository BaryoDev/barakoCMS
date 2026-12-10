using System.Security.Cryptography;
using System.Text;

namespace barakoCMS.Infrastructure.Auth;

/// <summary>
/// The random value that ties a device approval code to the password sign-in that asked for it.
/// Only its hash is stored. It is 256 bits from the system generator, so a plain SHA-256 is enough
/// and a check costs no more than a miss.
/// </summary>
internal static class OtpChallenge
{
    public static (string Challenge, string Hash) New()
    {
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return (challenge, HashOf(challenge));
    }

    /// <summary>True when <paramref name="presented"/> hashes to <paramref name="storedHash"/>, compared in constant time.</summary>
    public static bool Matches(string? presented, string? storedHash)
    {
        if (string.IsNullOrEmpty(presented) || string.IsNullOrEmpty(storedHash))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(HashOf(presented)), Encoding.UTF8.GetBytes(storedHash));
    }

    private static string HashOf(string challenge) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(challenge)));
}
