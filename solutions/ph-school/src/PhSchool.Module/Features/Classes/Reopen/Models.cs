using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Classes.Reopen;

internal sealed class Request
{
    public Guid Id { get; set; }

    public Guid TermId { get; set; }

    /// <summary>Why the term is opened again. It is kept with who did it and when.</summary>
    public string Reason { get; set; } = string.Empty;
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.TermId).NotEmpty();
        RuleFor(r => r.Reason).NotEmpty().MaximumLength(500);
    }
}
