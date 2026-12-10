using System.Text.Json;
using FluentValidation;
using barakoCMS.Infrastructure.Auth.Passkeys;

namespace barakoCMS.Features.Auth.Passkeys.SignInFinish;

internal class PasskeySignInFinishRequest
{
    /// <summary>What <c>navigator.credentials.get</c> returned, as its <c>toJSON()</c> gives it.</summary>
    public JsonElement Credential { get; set; }
}

internal class PasskeySignInFinishResponse
{
    public string Token { get; set; } = string.Empty;
    public DateTime Expiry { get; set; }
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime RefreshTokenExpiry { get; set; }

    /// <summary>True when the tenant requires MFA and this account has not enrolled. The token is limited to enrolment.</summary>
    public bool MfaEnrollmentRequired { get; set; }

    /// <summary>
    /// True when the passkey was good but the account has MFA enabled: no tokens are issued and the
    /// client finishes at /api/auth/mfa/verify with <see cref="MfaChallengeToken"/>.
    /// </summary>
    public bool RequiresMfa { get; set; }
    public string? MfaChallengeToken { get; set; }

    /// <summary>
    /// The second factors that can answer <see cref="MfaChallengeToken"/>. Always <c>totp</c> alone here: the passkey
    /// that just signed in cannot be the second factor too. Set with <see cref="RequiresMfa"/>.
    /// </summary>
    public string[]? MfaMethods { get; set; }
}

internal class PasskeySignInFinishRequestValidator : FastEndpoints.Validator<PasskeySignInFinishRequest>
{
    // The body is parsed and verified against a stored key, so an anonymous caller does not get to hand it a megabyte.
    public PasskeySignInFinishRequestValidator()
    {
        RuleFor(x => x.Credential).Must(c => c.ValueKind == JsonValueKind.Object).WithMessage("credential is the object the browser returned.");
        RuleFor(x => x.Credential)
            .Must(c => c.ValueKind != JsonValueKind.Object || c.GetRawText().Length <= PasskeyJson.MaxCredentialChars)
            .WithMessage("credential is too large.");
    }
}
