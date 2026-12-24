using barakoCMS.Models;
using FastEndpoints;

namespace PhSchool.Module.Features.Lis.Check;

internal sealed class Request : PaginatedRequest
{
    [QueryParam]
    public Guid? SectionId { get; set; }

    /// <summary>The calendar year the school year starts in, for the whole school.</summary>
    [QueryParam]
    public int? SchoolYear { get; set; }
}

/// <remarks>
/// <para><c>Learners</c>: How many are in the list that was read. Those who left are not in it.</para>
/// <para><c>Errors</c>, <c>Warnings</c>: Of the whole list, and not only of this page.</para>
/// <para><c>Items</c>: The findings of this page, in the order of the list.</para>
/// </remarks>
internal sealed record Response(
    string SchoolYear, int Learners, int Errors, int Warnings, string Note, IReadOnlyList<Finding> Items, int Page, int PageSize, int TotalItems);

/// <summary>Who a finding is about, by the place in the list: by grade level, section and name.</summary>
internal sealed record Listed(int Place, Guid LearnerId, Guid EnrolmentId, string Name, string GradeLevel, string? Section);

/// <remarks>
/// <para><c>Severity</c>: Error for something a DepEd guide says, Warning for something to look at.</para>
/// <para><c>Others</c>: The learners this one clashes with.</para>
/// </remarks>
internal sealed record Finding(string Code, string Severity, Listed Learner, string Problem, string Action, RuleReference Source, IReadOnlyList<Listed> Others);
