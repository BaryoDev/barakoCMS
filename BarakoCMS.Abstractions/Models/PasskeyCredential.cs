namespace barakoCMS.Models;

/// <summary>
/// A passkey a signed-in user registered for one tenant. Only the public half of the key is stored.
/// </summary>
public class PasskeyCredential
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The authenticator's credential id, base64url. Unique across the deployment.</summary>
    public string CredentialId { get; set; } = string.Empty;

    /// <summary>The COSE public key the authenticator reported, base64url.</summary>
    public string PublicKey { get; set; } = string.Empty;

    /// <summary>The last signature counter the authenticator reported. Zero for one that does not count.</summary>
    public long SignCount { get; set; }

    public Guid UserId { get; set; }

    /// <summary>The tenant the passkey was registered in. It signs in to that tenant only.</summary>
    public string TenantSlug { get; set; } = string.Empty;

    /// <summary>The name the user gave it, so they can tell their passkeys apart.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>How the authenticator says it can be reached (usb, nfc, ble, internal, hybrid).</summary>
    public List<string> Transports { get; set; } = new();

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? LastUsedAt { get; set; }
}
