using PhSchool.Module.Grading;
using PhSchool.Rules;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.ContentTypes;

/// <summary>The content type names, spelled the one way every entry must be stored under.</summary>
public static class SchoolTypes
{
    public const string Profile = "school-profile";
    public const string SchoolYear = "school-year";
    public const string Term = "school-term";
    public const string Section = "section";
    public const string Subject = "subject";
    public const string Class = "class";
    public const string Learner = "learner";
    public const string Guardian = "guardian";
    public const string Enrolment = "enrolment";
    public const string ClassRecordItem = "class-record-item";
    public const string Score = "score";
    public const string FeeScheduleLine = "fee-schedule-line";
    public const string LedgerEntry = "ledger-entry";
    public const string AttendanceDay = "attendance-day";
    public const string HealthRecord = "health-record";
    public const string SubsidyGrant = "subsidy-grant";
    public const string BillingLine = "billing-line";
    public const string LearnerDocument = "learner-document";
    public const string DocumentRequirement = "document-requirement";
    public const string PaymentPlan = "payment-plan";
    public const string PaymentPlanDate = "payment-plan-date";
    public const string Instalment = "instalment";
    public const string VoucherProgramme = "voucher-programme";
    public const string ProgrammeTerm = "programme-term";
    public const string SlotAllotment = "slot-allotment";
    public const string BillingStatement = "billing-statement";
    public const string BillingSummaryLine = "billing-summary-line";
    public const string TransferRecord = "transfer-record";
    public const string TuitionIncrease = "tuition-increase";
    public const string TuitionIncreaseUse = "tuition-increase-use";
    public const string GradingPolicy = "grading-policy";
    public const string ApprovedWeights = "approved-weights";
    public const string ScoreExcuse = "score-excuse";
    public const string LearningRating = "learning-rating";
    public const string YearEndRating = "year-end-rating";
    public const string OutsideGrade = "outside-grade";
    public const string TermLock = "term-lock";
    public const string TermReopening = "term-reopening";
    public const string MovedTermDecision = "moved-term-decision";
    public const string HeadDecision = "head-decision";
    public const string RemedialMark = "remedial-mark";
    public const string AwardClearance = "award-clearance";
    public const string ReportCardIssue = "report-card-issue";

    /// <summary>What a class has about one learner that a grade or rating comes from.</summary>
    internal static readonly string[] RecordsOfLearners = [Score, ScoreExcuse, OutsideGrade, LearningRating, YearEndRating, MovedTermDecision];
}

/// <summary>What the money of a tuition increase was spent on, as RA 12327 Sec. 4 divides it.</summary>
public enum IncreaseUse
{
    PayAndBenefits,
    FacilitiesAndOperatingCosts,
    Other,
}

/// <summary>How the choice values of these types line up with the enums of <c>PhSchool.Rules</c>.</summary>
public static class Choices
{
    public static readonly IReadOnlyDictionary<string, LedgerEntryKind> LedgerKinds = new Dictionary<string, LedgerEntryKind>
    {
        ["charge"] = LedgerEntryKind.Charge,
        ["discount"] = LedgerEntryKind.Discount,
        ["subsidy"] = LedgerEntryKind.SubsidyCredit,
        ["payment"] = LedgerEntryKind.Payment,
        ["refund"] = LedgerEntryKind.Refund,
        ["void"] = LedgerEntryKind.Void,
    };

    public static readonly IReadOnlyDictionary<string, LearnerOrigin> Origins = new Dictionary<string, LearnerOrigin>
    {
        ["new"] = LearnerOrigin.New,
        ["continuing"] = LearnerOrigin.Continuing,
        ["transferred-in"] = LearnerOrigin.TransferredIn,
        ["returning"] = LearnerOrigin.Returning,
    };

    /// <summary>The steps a document can be asked for at.</summary>
    public static readonly IReadOnlyDictionary<string, EnrolmentStatus> DocumentSteps = new Dictionary<string, EnrolmentStatus>
    {
        ["applying"] = EnrolmentStatus.Applied,
        ["assessment"] = EnrolmentStatus.Assessed,
        ["enrolment"] = EnrolmentStatus.Enrolled,
    };

    public static readonly IReadOnlyDictionary<string, Sex> Sexes = new Dictionary<string, Sex> { ["male"] = Sex.Male, ["female"] = Sex.Female };

    public static readonly IReadOnlyDictionary<string, RemainderPlacement> Remainders = new Dictionary<string, RemainderPlacement>
    {
        ["first-instalments"] = RemainderPlacement.FirstInstalments,
        ["last-instalment"] = RemainderPlacement.LastInstalment,
    };

    public static readonly IReadOnlyDictionary<string, GrantStatus> GrantStatuses = new Dictionary<string, GrantStatus>
    {
        ["pending"] = GrantStatus.Pending,
        ["active"] = GrantStatus.Active,
        ["ended"] = GrantStatus.Ended,
    };

    public static readonly IReadOnlyDictionary<string, BillingLineStatus> BillingStatuses = new Dictionary<string, BillingLineStatus>
    {
        ["draft"] = BillingLineStatus.Draft,
        ["sent"] = BillingLineStatus.Sent,
        ["paid"] = BillingLineStatus.Paid,
        ["cancelled"] = BillingLineStatus.Cancelled,
    };

    public static readonly IReadOnlyDictionary<string, IncreaseUse> IncreaseUses = new Dictionary<string, IncreaseUse>
    {
        ["pay-and-benefits"] = IncreaseUse.PayAndBenefits,
        ["facilities-and-operating-costs"] = IncreaseUse.FacilitiesAndOperatingCosts,
        ["other"] = IncreaseUse.Other,
    };

    /// <summary>How sure the school is of a rule it entered.</summary>
    public static readonly IReadOnlyDictionary<string, RuleStatus> SourceStatuses = new Dictionary<string, RuleStatus>
    {
        ["official-text"] = RuleStatus.OfficialText,
        ["secondary-source"] = RuleStatus.SecondarySource,
        ["school-policy"] = RuleStatus.SchoolPolicy,
        ["assumption"] = RuleStatus.Assumption,
    };

    /// <summary>What counts in a term in which a learner moved to another section.</summary>
    internal static readonly IReadOnlyDictionary<string, MovedTermChoice> MovedTermChoices = Spelled<MovedTermChoice>();

    /// <summary>What a decision of the school head is about.</summary>
    internal static readonly IReadOnlyDictionary<string, DecisionSubject> DecisionSubjects = Spelled<DecisionSubject>();

    /// <summary>How a school year ends for a learner whose grades leave it to the school head.</summary>
    public static readonly IReadOnlyDictionary<string, PromotionOutcome> Outcomes = Spelled<PromotionOutcome>();

    public static readonly IReadOnlyDictionary<string, AdoptionKind> Adoptions = Spelled<AdoptionKind>();

    public static readonly IReadOnlyDictionary<string, IntermediateRounding> IntermediateRoundings = Spelled<IntermediateRounding>();

    public static readonly IReadOnlyDictionary<string, HalfRounding> HalfRoundings = Spelled<HalfRounding>();

    /// <summary>Where the lowest grade of a report card is applied.</summary>
    public static readonly IReadOnlyDictionary<string, FloorPlace> FloorPlaces = Spelled<FloorPlace>();

    /// <summary>What is averaged first in an area graded in parts.</summary>
    public static readonly IReadOnlyDictionary<string, CompositeOrder> CompositeOrders = Spelled<CompositeOrder>();

    /// <summary>The rows of the table of weights.</summary>
    public static readonly IReadOnlyDictionary<string, LearningAreaGroup> WeightGroups = Spelled<LearningAreaGroup>();

    public static readonly IReadOnlyDictionary<string, SubsidyCeiling> Ceilings = new Dictionary<string, SubsidyCeiling>
    {
        ["tuition-only"] = SubsidyCeiling.TuitionOnly,
        ["tuition-and-other-fees"] = SubsidyCeiling.TuitionAndOtherFees,
    };

    /// <summary>Every value of an enum, written the way choices are, such as <c>shs-core</c>.</summary>
    private static Dictionary<string, T> Spelled<T>()
        where T : struct, Enum => Enum.GetValues<T>().ToDictionary(
            v => string.Concat(v.ToString().Select((c, i) => char.IsUpper(c) ? $"{(i > 0 ? "-" : string.Empty)}{char.ToLowerInvariant(c)}" : c.ToString())));
}
