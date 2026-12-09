using System.Text.Json;

namespace barakoCMS.Features.Auth.Passkeys.RegisterStart;

internal class PasskeyRegisterStartResponse
{
    /// <summary>The WebAuthn creation options, to pass to <c>navigator.credentials.create</c> as <c>publicKey</c>.</summary>
    public JsonElement Options { get; set; }

    /// <summary>When the challenge stops being accepted.</summary>
    public DateTime ExpiresAt { get; set; }
}
