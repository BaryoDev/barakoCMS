using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Enrolments.List;

internal sealed class Request : PaginatedRequest
{
    /// <summary>The calendar year the school year starts in.</summary>
    [QueryParam]
    public int SchoolYear { get; set; }

    /// <summary>Applied, Assessed, Enrolled, Completed, TransferredOut, Dropped or Cancelled. All of them when left out.</summary>
    [QueryParam]
    public string? Status { get; set; }

    public EnrolmentStatus? Only => Enum.TryParse<EnrolmentStatus>(Status, ignoreCase: true, out var status) ? status : null;
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.SchoolYear).InclusiveBetween(1900, 2200);
        RuleFor(r => r.Status).Must(s => string.IsNullOrWhiteSpace(s) || Enum.GetNames<EnrolmentStatus>().Contains(s, StringComparer.OrdinalIgnoreCase))
            .WithMessage($"Status is one of {string.Join(", ", Enum.GetNames<EnrolmentStatus>())}.");
    }
}

/// <summary>A page of the enrolments of a school year, by name. The counts are of the whole year, whatever status was asked for.</summary>
internal sealed class Response : PaginatedResponse<EnrolmentRow>
{
    /// <summary>One for each status, also where nobody has it.</summary>
    public IReadOnlyList<StatusCount> Counts { get; init; } = [];

    /// <summary>Every section of the year, also an empty one.</summary>
    public IReadOnlyList<SectionCount> Sections { get; init; } = [];
}

internal sealed record EnrolmentRow(Guid EnrolmentId, Guid LearnerId, string DisplayName, int GradeLevel, Guid? SectionId, string? Section, string Status);

internal sealed record StatusCount(string Status, int Count);

/// <param name="Enrolled">Learners who are enrolled in it now.</param>
internal sealed record SectionCount(Guid SectionId, string Name, int GradeLevel, int Enrolled);
