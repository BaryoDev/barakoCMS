using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Tenants.SiteMode;

internal sealed class SiteModeHandleRequestValidator : Validator<SiteModeHandleRequest>
{
    public SiteModeHandleRequestValidator()
    {
        RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
    }
}

internal sealed class SetSiteModeRequestValidator : Validator<SetSiteModeRequest>
{
    /// <summary>The values the <c>Mode</c> choice field of the site blueprint offers.</summary>
    public static readonly string[] Modes = ["Live", "Holding", "Private"];

    public SetSiteModeRequestValidator()
    {
        RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
        RuleFor(r => r.Mode)
            .Must(m => Modes.Contains(m, StringComparer.Ordinal))
            .WithMessage($"Mode is one of: {string.Join(", ", Modes)}.");
        RuleFor(r => r.Version).GreaterThanOrEqualTo(0);
    }
}
