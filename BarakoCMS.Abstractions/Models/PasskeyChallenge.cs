namespace barakoCMS.Models;

/// <summary>
/// The one-time challenge of a passkey registration, sign-in or second-factor answer, with the options sent to the browser.
/// It is spent by the first finish call that names it, whether or not that call verifies.
/// </summary>
public class PasskeyChallenge
{
    public const string RegistrationPurpose = "registration";
    public const string SignInPurpose = "sign-in";
    public const string MfaPurpose = "mfa";

    /// <summary>SHA-256 of the challenge bytes, lower-case hex. The browser sends the challenge back inside the signed client data.</summary>
    public string Id { get; set; } = string.Empty;

    public string Purpose { get; set; } = string.Empty;

    /// <summary>The tenant the ceremony started in. A finish in another tenant finds nothing.</summary>
    public string TenantSlug { get; set; } = string.Empty;

    /// <summary>The user a registration or a second-factor answer is for. Null for a sign-in, which does not name anyone.</summary>
    public Guid? UserId { get; set; }

    /// <summary>
    /// What ties a second-factor challenge to the pending sign-in it was started for: a hash of the MFA
    /// challenge token. Null for the other purposes. A finish that names another pending sign-in finds nothing.
    /// </summary>
    public string? Binding { get; set; }

    /// <summary>The options as sent, which the verification reads again.</summary>
    public string OptionsJson { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; }

    public bool Consumed { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
