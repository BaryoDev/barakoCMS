using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Classes.Grades;

internal sealed class Request
{
    public Guid Id { get; set; }

    /// <summary>One term. Left out, every term of the school year is answered.</summary>
    [QueryParam]
    public Guid? TermId { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

/// <remarks>
/// <para><c>Weights</c>: The learning areas whose weights are used, or null when the class has to say it.</para>
/// <para><c>Notes</c>: What stands behind every grade here, such as that nobody recorded what the school adopted.</para>
/// </remarks>
internal sealed record Response(
    Guid ClassId, string LearningArea, string? PartOf, string? Weights, string Section, int GradeLevel, string SchoolYear, IReadOnlyList<string> Notes,
    IReadOnlyList<TermLockAnswer> Terms, IReadOnlyList<LearnerGrades> Learners);

internal sealed record LearnerGrades(Guid EnrolmentId, string DisplayName, string Status, IReadOnlyList<GradeAnswer> Grades);
