using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>
/// One billed learner in the year being checked, with what earlier checks already concluded. The flags are how
/// one root cause stays one finding: a later check asks them before it speaks.
/// </summary>
internal sealed class LearnerCase(
    string learnerId,
    Learner? learner,
    IReadOnlyList<VoucherBillingLine> lines,
    IReadOnlyList<Enrolment> enrolments)
{
    public string LearnerId { get; } = learnerId;

    public Learner? Learner { get; } = learner;

    public IReadOnlyList<VoucherBillingLine> Lines { get; } = lines;

    /// <summary>This year's enrolments that took effect. An application is not here, cancelled or not.</summary>
    public IReadOnlyList<Enrolment> Enrolments { get; } = enrolments;

    /// <summary>Nothing more can usefully be said about these lines until the reported finding is settled.</summary>
    public bool Blocked { get; set; }

    public bool SharesANumber { get; set; }

    public bool BilledTwice { get; set; }

    /// <summary>Probably the same child as another case that is already counted.</summary>
    public bool CountedElsewhere { get; set; }

    public bool NeverAttended { get; set; }

    public bool StandingReported { get; set; }

    public bool GradeReported { get; set; }

    public bool TwoProgrammesReported { get; set; }

    public bool AmountReported { get; set; }

    public bool CreditReported { get; set; }

    /// <summary>What was paid above the charges is already explained.</summary>
    public bool ExcessReported { get; set; }

    /// <summary>Programmes whose ended grant is already reported, so a credit taken back for it is no second mistake.</summary>
    public HashSet<string> GrantEndReported { get; } = new(StringComparer.Ordinal);

    public HashSet<string> CreditVoided { get; } = new(StringComparer.Ordinal);

    public HashSet<string> WithoutGrant { get; } = new(StringComparer.Ordinal);

    public IEnumerable<string> ProgrammeIds =>
        Lines.Select(l => l.ProgrammeId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    /// <summary>The programmes this learner is billed under and has a grant for.</summary>
    public IEnumerable<string> GrantedProgrammeIds => ProgrammeIds.Where(p => !WithoutGrant.Contains(p));

    public IReadOnlyList<VoucherBillingLine> LinesOf(string programmeId) => [.. Lines.Where(l => l.ProgrammeId == programmeId)];

    public IReadOnlyList<GradeLevel> Grades => [.. Enrolments.Select(e => e.GradeLevel).Distinct()];

    public string GradeText => string.Join(" and ", Grades);
}
