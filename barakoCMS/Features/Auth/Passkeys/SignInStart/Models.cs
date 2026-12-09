using System.Text.Json;

namespace barakoCMS.Features.Auth.Passkeys.SignInStart;

internal class PasskeySignInStartResponse
{
    /// <summary>The WebAuthn request options, to pass to <c>navigator.credentials.get</c> as <c>publicKey</c>.</summary>
    public JsonElement Options { get; set; }

    /// <summary>When the challenge stops being accepted.</summary>
    public DateTime ExpiresAt { get; set; }
}
