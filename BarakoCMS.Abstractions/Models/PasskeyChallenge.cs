namespace barakoCMS.Models;

/// <summary>
/// The one-time challenge of a passkey registration or sign-in, with the options sent to the browser.
/// It is spent by the first finish call that names it, whether or not that call verifies.
/// </summary>
public class PasskeyChallenge
{
    public const string RegistrationPurpose = "registration";
    public const string SignInPurpose = "sign-in";

    /// <summary>SHA-256 of the challenge bytes, lower-case hex. The browser sends the challenge back inside the signed client data.</summary>
    public string Id { get; set; } = string.Empty;

    public string Purpose { get; set; } = string.Empty;

    /// <summary>The tenant the ceremony started in. A finish in another tenant finds nothing.</summary>
    public string TenantSlug { get; set; } = string.Empty;

    /// <summary>The user a registration is for. Null for a sign-in, which does not name anyone.</summary>
    public Guid? UserId { get; set; }

    /// <summary>The options as sent, which the verification reads again.</summary>
    public string OptionsJson { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; }

    public bool Consumed { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
