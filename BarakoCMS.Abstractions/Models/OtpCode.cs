namespace barakoCMS.Models;

/// <summary>The jobs a one-time code can do. A code only ever completes the one it was issued for.</summary>
public static class OtpPurposes
{
    /// <summary>Starts a passwordless sign-in, from <c>POST /api/auth/otp/request</c>.</summary>
    public const string SignIn = "sign-in";

    /// <summary>Approves a new device after a correct password, from <c>POST /api/auth/login</c>.</summary>
    public const string DeviceApproval = "device-approval";
}

/// <summary>
/// A one-time code sent to a user's email, for a sign-in or to approve a new device. The code itself is never stored,
/// only a hash, and it is single-use with a short expiry and a per-code attempt cap.
/// </summary>
public class OtpCode
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Recipient email, normalised to lowercase for lookup.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>BCrypt hash of the 6-digit code.</summary>
    public string CodeHash { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; }

    public int Attempts { get; set; }

    public bool Consumed { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>One of <see cref="OtpPurposes"/>. Null on a code stored before purposes existed; see <see cref="PurposeOrSignIn"/>.</summary>
    public string? Purpose { get; set; }

    /// <summary>The tenant the code was issued in. Null on a code stored before tenants were recorded.</summary>
    public string? TenantSlug { get; set; }

    /// <summary>The account the code was issued to, when the issuer knew it. Null on older codes.</summary>
    public Guid? UserId { get; set; }

    /// <summary>
    /// SHA-256 of the random challenge returned beside an approval code, base64. Spending the code
    /// where the tenant omits <c>otp</c> takes the challenge, so a mailbox alone is not enough.
    /// Null on a sign-in code and on codes stored before challenges existed.
    /// </summary>
    public string? ChallengeHash { get; set; }

    /// <summary>The purpose, reading a code with none stored as a sign-in code, which is all such a code ever was.</summary>
    public string PurposeOrSignIn() => Purpose ?? OtpPurposes.SignIn;
}
