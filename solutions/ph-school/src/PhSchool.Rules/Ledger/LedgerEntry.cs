using PhSchool.Rules.Model;

namespace PhSchool.Rules.Ledger;

public enum LedgerEntryKind
{
    Charge,
    Discount,
    SubsidyCredit,
    Payment,
    Refund,
    Void,
}

/// <summary>
/// One posted line. The amount is always positive and the kind decides which way it counts.
/// A payment or refund with a <see cref="SubsidyCode"/> is money from or back to the subsidy program,
/// so it never changes what the family owes.
/// </summary>
public sealed record LedgerEntry(
    string Id,
    string LearnerId,
    SchoolYear SchoolYear,
    DateOnly Date,
    string Reference,
    LedgerEntryKind Kind,
    Centavos Amount,
    string Description)
{
    /// <summary>The program that pays, such as ESC. Required on a subsidy credit, null for the family's own money.</summary>
    public string? SubsidyCode { get; init; }

    /// <summary>On a void, the entry it cancels.</summary>
    public string? VoidsEntryId { get; init; }

    /// <summary>On a void, why the entry was cancelled.</summary>
    public string? Reason { get; init; }

    public static LedgerEntry VoidOf(LedgerEntry target, string id, DateOnly date, string reference, string reason) =>
        new(id, target.LearnerId, target.SchoolYear, date, reference, LedgerEntryKind.Void, target.Amount, target.Description)
        {
            SubsidyCode = target.SubsidyCode,
            VoidsEntryId = target.Id,
            Reason = reason,
        };
}

/// <summary>What the family owes and what the subsidy programs owe. A negative amount is money held for them.</summary>
public readonly record struct AccountBalance(Centavos Family, Centavos Subsidy)
{
    public Centavos Total => Family + Subsidy;

    public static AccountBalance operator +(AccountBalance a, AccountBalance b) =>
        new(a.Family + b.Family, a.Subsidy + b.Subsidy);

    public static AccountBalance operator -(AccountBalance a) => new(-a.Family, -a.Subsidy);
}
