using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>
/// The records to check for one school year. Records of earlier years may be included. They are used only to
/// see who repeats a grade and what was billed before a programme began. An optional list left null means the
/// school has not supplied it, and the check says so. An empty list means the school has none. Record ids
/// appear in findings, so an id must never be an LRN or a name.
/// </summary>
public sealed record VoucherRecords(
    SchoolYear SchoolYear,
    IReadOnlyList<VoucherProgramme> Programmes,
    IReadOnlyList<Learner> Learners,
    IReadOnlyList<Enrolment> Enrolments,
    IReadOnlyList<VoucherGrant> Grants,
    IReadOnlyList<VoucherBillingLine> BillingLines)
{
    public IReadOnlyList<MonthlyAttendance>? Attendance { get; init; }

    public IReadOnlyList<LearnerCharges>? Charges { get; init; }

    public IReadOnlyList<SubsidyCredit>? SubsidyCredits { get; init; }

    public IReadOnlyList<DocumentOnFile>? Documents { get; init; }

    public IReadOnlyList<BillingSummaryLine>? BillingSummary { get; init; }

    public IReadOnlyList<SlotAllotment>? Slots { get; init; }

    public IReadOnlyList<TransferRecord>? TransferRecords { get; init; }

    public IReadOnlyList<BillingReceivable>? Receivables { get; init; }

    /// <summary>The day the check is made for. Only the age of a receivable needs it.</summary>
    public DateOnly? AsOf { get; init; }

    public VoucherCheckSettings Settings { get; init; } = new();
}

public enum GrantStatus
{
    /// <summary>Applied for or listed, not awarded.</summary>
    Pending,
    Active,

    /// <summary>Withdrawn, forfeited or expired, from <c>EndedOn</c>.</summary>
    Ended,
}

/// <remarks><c>Amount</c>: For the whole school year, all instalments together.</remarks>
public sealed record VoucherGrant(
    string Id,
    string LearnerId,
    string ProgrammeId,
    SchoolYear SchoolYear,
    string? CertificateNumber,
    Centavos Amount,
    GrantStatus Status,
    DateOnly? EndedOn = null);

public enum BillingLineStatus
{
    Draft,
    Sent,
    Paid,

    /// <summary>Withdrawn by the school or replaced. It is ignored.</summary>
    Cancelled,
}

/// <summary>One learner on one billing. LRN, certificate and grade are as written on the bill.</summary>
/// <remarks>
/// <para><c>BillingId</c>: The billing statement this line is part of.</para>
/// <para><c>Instalment</c>: Null when the line bills the whole year.</para>
/// </remarks>
public sealed record VoucherBillingLine(
    string Id,
    string BillingId,
    string ProgrammeId,
    string LearnerId,
    SchoolYear SchoolYear,
    string? Lrn,
    string? CertificateNumber,
    GradeLevel GradeLevel,
    Centavos Amount,
    BillingLineStatus Status,
    int? Instalment = null);

/// <remarks><c>Month</c>: Any date in the month.</remarks>
public sealed record MonthlyAttendance(
    string LearnerId,
    SchoolYear SchoolYear,
    DateOnly Month,
    int SchoolDays,
    int DaysPresent);

/// <summary>What the learner's account says for the year, before any subsidy.</summary>
public sealed record LearnerCharges(
    string LearnerId,
    SchoolYear SchoolYear,
    Centavos Tuition,
    Centavos OtherFees,
    Centavos Discounts,
    Centavos FamilyPaid);

/// <summary>A subsidy posted to a learner's account. A reversal is a second record with a negative amount.</summary>
/// <remarks>
/// Supply a voided credit together with its reversal. When both are left out, a void looks like a credit that is not
/// posted yet, and on a draft bill that is only a note.
/// </remarks>
public sealed record SubsidyCredit(
    string Id,
    string LearnerId,
    string ProgrammeId,
    SchoolYear SchoolYear,
    Centavos Amount);

/// <remarks><c>SchoolYear</c>: The year the document is for, null for one that does not change, such as a birth certificate.</remarks>
public sealed record DocumentOnFile(string LearnerId, string Kind, SchoolYear? SchoolYear);

public sealed record BillingSummaryLine(
    string BillingId,
    string ProgrammeId,
    GradeLevel GradeLevel,
    int Learners,
    Centavos Total);

/// <remarks><c>GradeLevel</c>: Null when the allotment is for the whole programme.</remarks>
public sealed record SlotAllotment(string ProgrammeId, SchoolYear SchoolYear, GradeLevel? GradeLevel, int Slots);

/// <summary>What another school's transfer record says about a learner who came from there.</summary>
/// <remarks>
/// <para><c>LastSchoolYear</c>: The last school year the learner was enrolled there.</para>
/// <para><c>ProgrammeId</c>: The programme the learner held a grant under there, if any.</para>
/// <para><c>BilledThere</c>: Whether that school billed the programme for <c>LastSchoolYear</c>. Null when the record does not say.</para>
/// </remarks>
public sealed record TransferRecord(
    string Id,
    string LearnerId,
    string OtherSchoolId,
    SchoolYear LastSchoolYear,
    GradeLevel GradeLevel,
    string? ProgrammeId,
    bool? BilledThere);

/// <summary>A billing the government owes, and when the wait for payment began.</summary>
public sealed record BillingReceivable(
    string BillingId,
    string ProgrammeId,
    DateOnly? DocumentsCompleteOn,
    DateOnly? PaidOn);
