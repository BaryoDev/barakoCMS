using FastEndpoints;
using FluentValidation;
using PhSchool.Module.Grading;

namespace PhSchool.Module.Features.ReportCards.Issued;

internal sealed class Request
{
    /// <summary>The enrolment.</summary>
    public Guid Id { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

internal sealed record Response(Guid EnrolmentId, IReadOnlyList<IssueAnswer> Issued);

/// <summary>One card as it was given out, and what the records say differently now.</summary>
/// <remarks>
/// <para><c>Differences</c>: Empty when a card issued now would print the same, and null when none can be made now, which <c>WhyNotCompared</c> explains.</para>
/// </remarks>
internal sealed record IssueAnswer(
    Guid Id, int ThroughTerm, int Version, Guid By, string At, string File, CardAnswer Card, IReadOnlyList<CardDifference>? Differences,
    IReadOnlyList<string> WhyNotCompared);
