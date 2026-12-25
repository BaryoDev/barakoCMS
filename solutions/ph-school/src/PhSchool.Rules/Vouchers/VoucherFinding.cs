namespace PhSchool.Rules.Vouchers;

public enum FindingSeverity
{
    /// <summary>Cannot be checked yet, and why. Or a date to watch.</summary>
    Info,

    /// <summary>Needs a person to look.</summary>
    Warning,

    /// <summary>The records contradict each other, or break a rule read in the official text. It would be disallowed.</summary>
    Error,
}

public enum RecordKind
{
    Programme,
    Learner,
    BillingLine,
    Billing,
    Grant,
    Enrolment,
    SubsidyCredit,
    TransferRecord,
    SubsidyPayment,
}

public readonly record struct RecordRef(RecordKind Kind, string Id);

/// <summary>One thing to fix. The text holds record ids only, never a name, a birth date or an LRN.</summary>
/// <remarks><c>Rule</c>: The programme rule the finding rests on. Null when the school's own records are enough.</remarks>
public sealed record VoucherFinding(
    string Code,
    FindingSeverity Severity,
    IReadOnlyList<RecordRef> Records,
    string Problem,
    string Evidence,
    string Action,
    RuleSource? Rule)
{
    public string Message => $"{Problem} {Evidence} {Action}";
}

/// <summary>Stable codes. A code is never reused for another meaning.</summary>
public static class VoucherCodes
{
    public const string UnknownLearner = "VCH-UNKNOWN-LEARNER";
    public const string NoEnrolment = "VCH-NO-ENROLMENT";
    public const string NeverAttended = "VCH-NEVER-ATTENDED";
    public const string NoAttendanceRecord = "VCH-NO-ATTENDANCE-RECORD";
    public const string AttendanceStops = "VCH-ATTENDANCE-STOPS";
    public const string EnrolledLate = "VCH-ENROLLED-AFTER-CUT-OFF";
    public const string LeftEarly = "VCH-LEFT-BEFORE-CUT-OFF";
    public const string LeftDateMissing = "VCH-LEFT-DATE-MISSING";
    public const string EnrolmentCancelled = "VCH-ENROLMENT-CANCELLED";

    public const string AttendanceStartsLate = "VCH-ATTENDANCE-STARTS-LATE";
    public const string PresentAfterLeaving = "VCH-PRESENT-AFTER-LEAVING";
    public const string GradeDoesNotFollow = "VCH-GRADE-DOES-NOT-FOLLOW";
    public const string BirthDateNotPossible = "VCH-BIRTH-DATE-NOT-POSSIBLE";
    public const string ManyBornOnOneDay = "VCH-MANY-BORN-ON-ONE-DAY";
    public const string TwoEnrolments = "VCH-TWO-ENROLMENTS";
    public const string AttendanceNotPossible = "VCH-ATTENDANCE-NOT-POSSIBLE";

    public const string BillRepeats = "VCH-BILL-REPEATS";
    public const string MaybeOneBillTwice = "VCH-MAYBE-ONE-BILL-TWICE";
    public const string SameLearnerTwice = "VCH-BILLED-TWICE";
    public const string SameLrn = "VCH-SAME-LRN";
    public const string SameCertificate = "VCH-SAME-CERTIFICATE";
    public const string ProbableDuplicate = "VCH-PROBABLE-DUPLICATE";
    public const string MaybeSameChild = "VCH-MAYBE-SAME-CHILD";
    public const string BilledByTwoSchools = "VCH-BILLED-BY-TWO-SCHOOLS";

    public const string LrnSwapped = "VCH-LRN-SWAPPED";
    public const string LrnOnAnotherRecord = "VCH-LRN-ON-ANOTHER-RECORD";
    public const string CertificateOnAnotherGrant = "VCH-CERTIFICATE-ON-ANOTHER-GRANT";

    public const string LrnMissing = "VCH-LRN-MISSING";
    public const string LrnMalformed = "VCH-LRN-MALFORMED";
    public const string LrnDiffers = "VCH-LRN-DIFFERS";
    public const string CertificateDiffers = "VCH-CERTIFICATE-DIFFERS";
    public const string DocumentsMissing = "VCH-DOCUMENTS-MISSING";
    public const string PaperAfterBill = "VCH-PAPER-AFTER-BILL";
    public const string DateNotPossible = "VCH-DATE-NOT-POSSIBLE";

    public const string BeforeProgrammeBegan = "VCH-BEFORE-PROGRAMME-BEGAN";
    public const string NoGrant = "VCH-NO-GRANT";
    public const string GrantEnded = "VCH-GRANT-ENDED";
    public const string TwoGrants = "VCH-TWO-GRANTS";
    public const string GradeDiffers = "VCH-GRADE-DIFFERS";
    public const string GradeNotCovered = "VCH-GRADE-NOT-COVERED";
    public const string TwoProgrammes = "VCH-TWO-PROGRAMMES";
    public const string Repeater = "VCH-REPEATER";
    public const string Transferee = "VCH-TRANSFEREE";

    public const string SchoolYearDiffers = "VCH-SCHOOL-YEAR-DIFFERS";
    public const string InstalmentWrong = "VCH-INSTALMENT-WRONG";
    public const string AmountNotPossible = "VCH-AMOUNT-NOT-POSSIBLE";
    public const string AmountDiffers = "VCH-AMOUNT-DIFFERS";
    public const string AmountNotPublished = "VCH-AMOUNT-NOT-PUBLISHED";
    public const string AboveCharges = "VCH-ABOVE-CHARGES";
    public const string ChargesNotPossible = "VCH-CHARGES-NOT-POSSIBLE";
    public const string NoCharges = "VCH-NO-CHARGES";
    public const string ChargesNotLinked = "VCH-CHARGES-NOT-LINKED";
    public const string NeverCredited = "VCH-NEVER-CREDITED";
    public const string CreditVoided = "VCH-CREDIT-VOIDED";
    public const string CreditDiffers = "VCH-CREDIT-DIFFERS";
    public const string CreditWithoutGrant = "VCH-CREDIT-WITHOUT-GRANT";

    public const string PaidShort = "VCH-PAID-SHORT";
    public const string PaidTooMuch = "VCH-PAID-TOO-MUCH";
    public const string PaymentDivided = "VCH-PAYMENT-DIVIDED";
    public const string SentBackTooMuch = "VCH-SENT-BACK-TOO-MUCH";
    public const string PaymentDiffers = "VCH-PAYMENT-DIFFERS";
    public const string PaymentIncomplete = "VCH-PAYMENT-INCOMPLETE";
    public const string PaidBeforeBilled = "VCH-PAID-BEFORE-BILLED";
    public const string NotMarkedPaid = "VCH-NOT-MARKED-PAID";
    public const string PaidBillWithoutLines = "VCH-PAID-BILL-WITHOUT-LINES";
    public const string PaidLineCancelled = "VCH-PAID-LINE-CANCELLED";
    public const string MoneyWithoutClaim = "VCH-MONEY-WITHOUT-CLAIM";

    public const string NotBilled = "VCH-NOT-BILLED";
    public const string ProgrammeNotBilled = "VCH-PROGRAMME-NOT-BILLED";
    public const string InstalmentNotBilled = "VCH-INSTALMENT-NOT-BILLED";
    public const string OverSlots = "VCH-OVER-SLOTS";
    public const string SummaryDiffers = "VCH-SUMMARY-DIFFERS";

    public const string NoBillingYet = "VCH-INFO-NO-BILLING-YET";
    public const string CreditNotPosted = "VCH-INFO-CREDIT-NOT-POSTED";
    public const string NoSummary = "VCH-INFO-NO-SUMMARY";
    public const string InputMissing = "VCH-INFO-NOT-SUPPLIED";
    public const string RuleUnknown = "VCH-INFO-RULE-UNKNOWN";
    public const string RulesUnconfirmed = "VCH-INFO-RULES-UNCONFIRMED";
    public const string FundsToConfirm = "VCH-INFO-FUNDS-TO-CONFIRM";
    public const string EnrolmentDateMissing = "VCH-INFO-ENROLMENT-DATE-MISSING";
    public const string LeftSameGradeLastYear = "VCH-INFO-LEFT-SAME-GRADE-LAST-YEAR";
    public const string AwaitingPayment = "VCH-INFO-AWAITING-PAYMENT";
    public const string PaidLate = "VCH-INFO-PAID-LATE";
    public const string PaymentNotPosted = "VCH-INFO-PAYMENT-NOT-POSTED";
    public const string PartPaid = "VCH-INFO-PART-PAID";
    public const string WaitingForPaper = "VCH-INFO-WAITING-FOR-PAPER";
    public const string GrantAfterBill = "VCH-INFO-GRANT-AFTER-BILL";
    public const string BillBeforeCutOff = "VCH-INFO-BILL-BEFORE-CUT-OFF";
    public const string BilledInParts = "VCH-INFO-BILLED-IN-PARTS";
    public const string OtherSchoolsNotCompared = "VCH-INFO-OTHER-SCHOOLS";
    public const string PaperAfterCutOff = "VCH-INFO-PAPER-AFTER-CUT-OFF";
}
