using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Sections.Learners;

internal sealed class Request : PaginatedRequest
{
    public Guid Id { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

/// <summary>
/// One learner on the list of a section. <c>Status</c> is <c>Moved</c> for one who is in another section now, and
/// <c>LeftOn</c> is null while the learner has not left.
/// </summary>
internal sealed record SectionLearner(
    Guid EnrolmentId, Guid LearnerId, string LastName, string FirstName, string? MiddleName, string? NameExtension, string Sex, string Status,
    string DisplayName, DateOnly? EnrolledOn, DateOnly? LeftOn);
