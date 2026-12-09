using System.Text.Json;
using FluentValidation;

namespace barakoCMS.Features.Auth.Mfa.PasskeyStart;

internal class MfaPasskeyStartRequest
{
    /// <summary>The challenge token the first factor returned with <c>requiresMfa</c>.</summary>
    public string ChallengeToken { get; set; } = string.Empty;
}

internal class MfaPasskeyStartResponse
{
    /// <summary>The WebAuthn request options, to pass to <c>navigator.credentials.get</c> as <c>publicKey</c>. They list the user's own passkeys only.</summary>
    public JsonElement Options { get; set; }

    /// <summary>When the challenge stops being accepted.</summary>
    public DateTime ExpiresAt { get; set; }
}

internal class MfaPasskeyStartRequestValidator : FastEndpoints.Validator<MfaPasskeyStartRequest>
{
    public MfaPasskeyStartRequestValidator() => RuleFor(x => x.ChallengeToken).NotEmpty().MaximumLength(8192);
}
