using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Learners.Search;

/// <summary>Sent in the body, so that no name is in an address or a log of addresses.</summary>
internal sealed class Request : PaginatedRequest
{
    /// <summary>Parts of a name in any order, or a whole LRN for a caller who may see LRNs.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>The calendar year the school year starts in. The enrolment told with each learner is of this year.</summary>
    public int SchoolYear { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Text).Must(t => t?.Trim().Length is >= 2 and <= 100).WithMessage("Search with 2 to 100 characters.");
        RuleFor(r => r.SchoolYear).InclusiveBetween(1900, 2200);
    }
}

/// <summary>A learner with the enrolment of the year asked for. Without one, the four about it are null.</summary>
/// <remarks><c>Lrn</c>: Null when there is none and also when the caller may not see it. <c>BirthDate</c> is null for the same reason.
/// <c>TellApart</c>: What tells two children of one name apart: the birth date for who may see it, else the grade level and section.</remarks>
internal sealed record FoundLearner(
    Guid LearnerId, string DisplayName, string? Lrn, Guid? EnrolmentId, int? GradeLevel, string? Section, string? Status,
    DateOnly? BirthDate, string? TellApart);
