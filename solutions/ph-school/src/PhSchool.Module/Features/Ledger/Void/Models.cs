using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Ledger.Void;

internal sealed class Request
{
    public Guid Id { get; set; }

    public DateOnly VoidedOn { get; set; }

    public string Reason { get; set; } = string.Empty;
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.VoidedOn).NotEmpty();
        RuleFor(r => r.Reason).NotEmpty().MaximumLength(500);
    }
}
