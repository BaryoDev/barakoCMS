using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Awards.List;

internal sealed class Request
{
    /// <summary>The calendar year the school year starts in.</summary>
    [QueryParam]
    public int SchoolYear { get; set; }

    [QueryParam]
    public int GradeLevel { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.SchoolYear).InclusiveBetween(1900, 2200);
        RuleFor(r => r.GradeLevel).InclusiveBetween(0, 12);
    }
}

/// <remarks>
/// <para><c>Learners</c>: How many were looked at. Each of them is in <c>Awardees</c>, <c>NotDecided</c> or <c>NotQualified</c>.</para>
/// <para><c>Awardees</c>: By name and without a rank.</para>
/// <para><c>CouldDiffer</c>: Those whose result another answer to an open question would change.</para>
/// </remarks>
internal sealed record Response(
    string SchoolYear, int GradeLevel, int Learners, IReadOnlyList<string> Notes, IReadOnlyList<AwardLearner> Awardees, IReadOnlyList<AwardReasons> NotDecided,
    IReadOnlyList<AwardReasons> NotQualified, IReadOnlyList<AwardLearner> CouldDiffer, IReadOnlyList<AreaAward> LearningAreas);

internal sealed record AwardLearner(Guid EnrolmentId, string DisplayName, string Section);

internal sealed record AwardReasons(AwardLearner Learner, IReadOnlyList<string> Reasons);

/// <summary>The highest final grade of the grade level in one learning area. Nobody has it while a final grade is missing, which <c>Reasons</c> says.</summary>
internal sealed record AreaAward(string LearningArea, int? Grade, IReadOnlyList<AwardLearner> Awardees, IReadOnlyList<string> Reasons);
