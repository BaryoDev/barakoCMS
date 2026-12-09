using System.Text.Json;
using barakoCMS.Infrastructure.Auth.Passkeys;
using FluentValidation;

namespace barakoCMS.Features.Auth.Mfa.PasskeyFinish;

internal class MfaPasskeyFinishRequest
{
    /// <summary>The same challenge token the start call was given. A passkey started for another pending sign-in does not finish this one.</summary>
    public string ChallengeToken { get; set; } = string.Empty;

    /// <summary>What <c>navigator.credentials.get</c> returned, as its <c>toJSON()</c> gives it.</summary>
    public JsonElement Credential { get; set; }
}

internal class MfaPasskeyFinishRequestValidator : FastEndpoints.Validator<MfaPasskeyFinishRequest>
{
    // The body is parsed and verified against a stored key, so an anonymous caller does not get to hand it a megabyte.
    public MfaPasskeyFinishRequestValidator()
    {
        RuleFor(x => x.ChallengeToken).NotEmpty().MaximumLength(8192);
        RuleFor(x => x.Credential).Must(c => c.ValueKind == JsonValueKind.Object).WithMessage("credential is the object the browser returned.");
        RuleFor(x => x.Credential)
            .Must(c => c.ValueKind != JsonValueKind.Object || c.GetRawText().Length <= PasskeyJson.MaxCredentialChars)
            .WithMessage("credential is too large.");
    }
}
