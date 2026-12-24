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
/// <para><c>Ratings</c>: The ratings this grade level is given, in the order of the rules, or null when it is graded with numbers.</para>
/// </remarks>
internal sealed record Response(
    Guid ClassId, string LearningArea, string? PartOf, string? Weights, string Section, int GradeLevel, string SchoolYear, IReadOnlyList<string> Notes,
    IReadOnlyList<RatingChoice>? Ratings, IReadOnlyList<TermLockAnswer> Terms, IReadOnlyList<LearnerGrades> Learners);

/// <summary><c>Code</c> is what is saved and <c>Words</c> is what it stands for.</summary>
internal sealed record RatingChoice(string Code, string Words);

/// <remarks>
/// <para><c>Status</c>: That of the enrolment, or <c>Moved</c> for a learner who is in another section now. Their grades here are what this class gave.</para>
/// <para><c>LeftOn</c>: The day the learner left this section, by moving or by leaving the school.</para>
/// <para><c>YearEndRating</c>: The code for the whole year, or null. <c>YearEndRatingId</c> is its entry, also of one that was cleared.</para>
/// <para><c>Earlier</c>: What classes the learner was in before have for the terms asked about.</para>
/// </remarks>
internal sealed record LearnerGrades(
    Guid EnrolmentId, string DisplayName, string Status, DateOnly? LeftOn, IReadOnlyList<GradeAnswer> Grades, string? YearEndRating, Guid? YearEndRatingId,
    IReadOnlyList<EarlierScores> Earlier);
