using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Sections.Grades;

internal sealed class Request
{
    public Guid Id { get; set; }

    /// <summary>One term. Left out, every term and the end of the year are answered.</summary>
    [QueryParam]
    public Guid? TermId { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

internal sealed record Response(
    Guid SectionId, string Section, int GradeLevel, string SchoolYear, IReadOnlyList<string> Notes, IReadOnlyList<AreaLocks> LearningAreas,
    IReadOnlyList<SectionLearner> Learners);

internal sealed record AreaLocks(Guid ClassId, string LearningArea, string? PartOf, string? TeacherName, IReadOnlyList<TermLockAnswer> Terms);

/// <remarks>
/// <para><c>Status</c>: That of the enrolment, or <c>Moved</c> for a learner who is in another section now. Their grades here are what this section gave.</para>
/// <para><c>LeftOn</c>: The day the learner left this section, by moving or by leaving the school.</para>
/// <para><c>YearEnd</c>: Null for one term, for a grade level that is not graded with numbers, and for a learner who moved.</para>
/// </remarks>
internal sealed record SectionLearner(
    Guid EnrolmentId, string DisplayName, string Status, DateOnly? LeftOn, IReadOnlyList<AreaTermGrade> Grades, YearEndAnswer? YearEnd);

/// <remarks>
/// <para><c>Grade</c>: Null exactly when <c>Reasons</c> says why.</para>
/// <para><c>LearningArea</c>: Also one this section does not teach, when the learner was graded in it before.</para>
/// <para><c>BroughtFrom</c>: The section the learner was in before, when the grade is from there.</para>
/// <para><c>ChangedAfterLock</c>: Set when the term is locked and the records of today would give another grade.</para>
/// </remarks>
internal sealed record AreaTermGrade(
    Guid ClassId, string LearningArea, int Term, string State, int? Grade, IReadOnlyList<string> Reasons, RatingAnswer? Rating, EarlierClass? BroughtFrom,
    bool NeedsDecision, string? ChangedAfterLock);

internal sealed record YearEndAnswer(IReadOnlyList<FinalAnswer> Finals, int? GeneralAverage, IReadOnlyList<string> Reasons, IReadOnlyList<OpenAnswer> Open);

/// <summary><c>Counts</c> is false for an area the school head left out, which is then not in the average.</summary>
internal sealed record FinalAnswer(string LearningArea, bool Counts, int? Grade, bool? Passed, IReadOnlyList<string> Reasons, IReadOnlyList<OpenAnswer> Open);
