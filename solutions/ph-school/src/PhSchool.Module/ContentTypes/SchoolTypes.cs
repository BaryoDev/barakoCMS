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
    public const string SubsidyGrant = "subsidy-grant";
    public const string BillingLine = "billing-line";
    public const string LearnerDocument = "learner-document";
}

/// <summary>What a ledger entry is. Amounts are always positive; the kind says which way they count.</summary>
public static class LedgerKinds
{
    public const string Charge = "charge";
    public const string Discount = "discount";
    public const string Subsidy = "subsidy";
    public const string Payment = "payment";
    public const string Refund = "refund";
    public const string Void = "void";

    public static readonly IReadOnlyList<string> All = [Charge, Discount, Subsidy, Payment, Refund, Void];

    /// <summary>The kinds that need a written reason.</summary>
    public static readonly IReadOnlyList<string> NeedReason = [Discount, Refund, Void];
}
