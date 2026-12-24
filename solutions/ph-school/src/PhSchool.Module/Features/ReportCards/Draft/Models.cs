using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.ReportCards.Draft;

internal sealed class Request
{
    /// <summary>The enrolment.</summary>
    public Guid Id { get; set; }

    [QueryParam]
    public int ThroughTerm { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.ThroughTerm).InclusiveBetween(1, 12);
    }
}

/// <summary>The card as it would be issued now. <c>Card</c> is null exactly when <c>Reasons</c> says why. <c>ForStaff</c> is never printed.</summary>
internal sealed record Response(Guid EnrolmentId, CardAnswer? Card, IReadOnlyList<string> Reasons, IReadOnlyList<string> ForStaff);
