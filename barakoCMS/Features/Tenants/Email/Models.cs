using barakoCMS.Features.Settings.TenantEmail;
using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Tenants.Email;

internal sealed class TenantEmailHandleRequest
{
    /// <summary>The handle of the tenant whose mail override is read.</summary>
    public string Handle { get; set; } = string.Empty;
}

internal sealed class SetTenantEmailRequest
{
    /// <summary>The handle of the tenant whose mail override is written.</summary>
    public string Handle { get; set; } = string.Empty;

    /// <summary>Null leaves the stored key alone; empty clears it, so the host default applies again.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Null leaves it alone; empty clears it, so the host default applies again.</summary>
    public string? FromAddress { get; set; }
}

internal sealed class TenantEmailHandleRequestValidator : Validator<TenantEmailHandleRequest>
{
    public TenantEmailHandleRequestValidator() =>
        RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
}

internal sealed class SetTenantEmailRequestValidator : Validator<SetTenantEmailRequest>
{
    public SetTenantEmailRequestValidator()
    {
        RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
        TenantEmailRules.Apply(this, x => x.FromAddress, x => x.ApiKey);
    }
}
