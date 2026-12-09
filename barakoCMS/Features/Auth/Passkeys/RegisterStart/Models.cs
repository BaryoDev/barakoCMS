using System.Text.Json;

namespace barakoCMS.Features.Auth.Passkeys.RegisterStart;

internal class PasskeyRegisterStartRequest
{
    /// <summary>
    /// The account's password, for an account that has one and no MFA. An account with MFA sends a
    /// step-up token in <c>X-Step-Up</c> instead, and one with neither must have signed in a few minutes ago.
    /// </summary>
    public string? CurrentPassword { get; set; }
}

internal class PasskeyRegisterStartResponse
{
    /// <summary>The WebAuthn creation options, to pass to <c>navigator.credentials.create</c> as <c>publicKey</c>.</summary>
    public JsonElement Options { get; set; }

    /// <summary>When the challenge stops being accepted.</summary>
    public DateTime ExpiresAt { get; set; }
}
