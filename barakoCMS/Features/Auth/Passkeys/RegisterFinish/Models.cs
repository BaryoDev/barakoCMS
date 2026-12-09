using System.Text.Json;
using FluentValidation;
using barakoCMS.Infrastructure.Auth.Passkeys;

namespace barakoCMS.Features.Auth.Passkeys.RegisterFinish;

internal class PasskeyRegisterFinishRequest
{
    /// <summary>The name the user gives the passkey, up to 64 characters.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>What <c>navigator.credentials.create</c> returned, as its <c>toJSON()</c> gives it.</summary>
    public JsonElement Credential { get; set; }
}

internal class PasskeyResponse
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public List<string> Transports { get; set; } = [];
}

internal class PasskeyRegisterFinishRequestValidator : FastEndpoints.Validator<PasskeyRegisterFinishRequest>
{
    public const int MaxNameLength = 64;

    public PasskeyRegisterFinishRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(MaxNameLength);
        RuleFor(x => x.Name).Must(n => n is null || !n.Any(char.IsControl)).WithMessage("The name cannot hold control characters.");
        RuleFor(x => x.Credential).Must(c => c.ValueKind == JsonValueKind.Object).WithMessage("credential is the object the browser returned.");
        RuleFor(x => x.Credential)
            .Must(c => c.ValueKind != JsonValueKind.Object || c.GetRawText().Length <= PasskeyJson.MaxCredentialChars)
            .WithMessage("credential is too large.");
    }
}
