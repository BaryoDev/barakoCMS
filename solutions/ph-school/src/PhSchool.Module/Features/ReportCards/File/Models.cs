using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.ReportCards.File;

internal sealed class Request
{
    /// <summary>The issued card.</summary>
    public Guid Id { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}
