using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Assessment.GradeLevel;

internal sealed class Request
{
    /// <summary>The calendar year the school year starts in.</summary>
    public int SchoolYear { get; set; }

    public int GradeLevel { get; set; }

    /// <summary>The date of the charges and of the assessment.</summary>
    public DateOnly On { get; set; }

    /// <summary>The payment plan that gives the due dates. Left out, every charge is due on its own date.</summary>
    public Guid? PlanId { get; set; }

    /// <summary>Enrolments to pass over, for a learner whose papers are not complete.</summary>
    public IReadOnlyList<Guid> LeaveOut { get; set; } = [];

    /// <summary>Works everything out, answers, and stores nothing.</summary>
    public bool DryRun { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.SchoolYear).InclusiveBetween(1900, 2200);
        RuleFor(r => r.GradeLevel).InclusiveBetween(0, 12);
        RuleFor(r => r.On).NotEmpty();
    }
}

/// <remarks>
/// <para><c>Stored</c>: False for a dry run.</para>
/// <para><c>AlreadyDone</c>: Enrolments that had nothing left to do.</para>
/// <para><c>NotDone</c>: Enrolments nothing was done for because a person has to decide first. The others were still done.</para>
/// <para><c>ChargedForAnotherGrade</c>: Enrolments that have fees of another grade level of this year on the account. They are
/// charged like the others, and nothing is voided: a person decides what no longer applies.</para>
/// </remarks>
internal sealed record Response(
    bool Stored, IReadOnlyList<AssessedEnrolment> Assessed, IReadOnlyList<Guid> AlreadyDone, IReadOnlyList<Guid> LeftOut, IReadOnlyList<EnrolmentNotDone> NotDone,
    IReadOnlyList<EnrolmentToLookAt> ChargedForAnotherGrade);

internal sealed record EnrolmentToLookAt(Guid EnrolmentId, Guid LearnerId, string Reason);

internal sealed record EnrolmentNotDone(Guid EnrolmentId, Guid LearnerId, string Reason);

/// <remarks>
/// <para><c>Charged</c>: Pesos charged now.</para>
/// <para><c>Subsidised</c>: Pesos of active grants put on the account now.</para>
/// <para><c>Instalments</c>: Due dates made now.</para>
/// <para><c>Moved</c>: Whether the enrolment went from Applied to Assessed.</para>
/// </remarks>
internal sealed record AssessedEnrolment(Guid EnrolmentId, Guid LearnerId, decimal Charged, decimal Subsidised, int Instalments, bool Moved)
{
    /// <summary>Null when the caller may not read the learner.</summary>
    public string? DisplayName { get; init; }
}
