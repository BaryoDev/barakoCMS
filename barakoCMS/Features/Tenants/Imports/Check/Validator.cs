using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Tenants.Imports.Check;

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Handle).NotEmpty().WithMessage("A tenant handle is needed.");
        RuleFor(r => r.File)
            .NotEmpty().WithMessage("file is needed.")
            .Must(TenantImportOptions.IsValidFileName)
            .WithMessage("file must be a bare .zip name of letters, digits, dot, dash and underscore, at most 200 characters.");
    }
}
