namespace PhSchool.Rules.Ledger;

/// <summary>
/// Something wrong with a ledger or an assessment. <see cref="Blocks"/> is false for a flag that a
/// person should look at but that does not stop the work. The message never holds learner data.
/// </summary>
public sealed record LedgerProblem(string Code, bool Blocks, string Message, string? EntryId = null);

/// <summary>A value, or the problems that stopped it. Flags that do not block come with the value.</summary>
public sealed record LedgerResult<T>(T? Value, IReadOnlyList<LedgerProblem> Problems)
    where T : class;

public static class LedgerCodes
{
    public const string IdMissing = "ledger.id.missing";
    public const string IdDuplicate = "ledger.id.duplicate";
    public const string LearnerMissing = "ledger.learner.missing";
    public const string ReferenceMissing = "ledger.reference.missing";
    public const string ReferenceDuplicate = "ledger.reference.duplicate";
    public const string ReferenceSharedBySubsidy = "ledger.reference.shared-by-subsidy";
    public const string KindUnknown = "ledger.kind.unknown";
    public const string AmountNotPositive = "ledger.amount.not-positive";
    public const string AmountTooLarge = "ledger.amount.too-large";
    public const string PlanInvalid = "ledger.plan.invalid";
    public const string RestoredDueDateNotDecided = "ledger.subsidy.restored-due-date-not-decided";
    public const string SubsidyCodeMissing = "ledger.subsidy-code.missing";
    public const string SubsidyCodeNotAllowed = "ledger.subsidy-code.not-allowed";
    public const string VoidTargetNotAllowed = "ledger.void.target-not-allowed";
    public const string VoidTargetMissing = "ledger.void.target-missing";
    public const string VoidOfVoid = "ledger.void.of-void";
    public const string VoidTwice = "ledger.void.twice";
    public const string VoidReasonMissing = "ledger.void.reason-missing";
    public const string VoidAccountMismatch = "ledger.void.account-mismatch";
    public const string VoidAmountMismatch = "ledger.void.amount-mismatch";
    public const string VoidBeforeTarget = "ledger.void.before-target";

    public const string FeeScheduleMismatch = "fees.schedule.mismatch";
    public const string FeeLineInvalid = "fees.line.invalid";
    public const string FeeLineDuplicate = "fees.line.duplicate";
    public const string DiscountInvalid = "fees.discount.invalid";
    public const string DiscountDuplicate = "fees.discount.duplicate";
    public const string DiscountLineUnknown = "fees.discount.line-unknown";
    public const string DiscountTooLarge = "fees.discount.too-large";
}
