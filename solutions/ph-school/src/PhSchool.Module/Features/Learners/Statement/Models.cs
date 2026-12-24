using FastEndpoints;
using FluentValidation;
using PhSchool.Rules.Ledger;

namespace PhSchool.Module.Features.Learners.Statement;

internal sealed class Request
{
    public Guid Id { get; set; }

    /// <summary>The calendar year the school year starts in.</summary>
    [QueryParam]
    public int SchoolYear { get; set; }

    /// <summary>Entries dated after this are left out. Today in the Philippines when not given.</summary>
    [QueryParam]
    public DateOnly? AsOf { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.SchoolYear).InclusiveBetween(1900, 2200);
    }
}

/// <summary>
/// Amounts are pesos. A negative balance is money the school holds for the family or the program. <c>LastEntryOn</c>
/// is the date of the last entry of the year, however late the question is, so a screen never has to look further.
/// </summary>
internal sealed record Response(
    Guid LearnerId,
    string SchoolYear,
    DateOnly AsOf,
    IReadOnlyList<Line> Lines,
    decimal FamilyOwes,
    decimal SubsidyOwes,
    decimal FamilyOwesFromEarlierYears,
    decimal SubsidyOwesFromEarlierYears,
    Totals Totals,
    IReadOnlyList<Program> Programs,
    IReadOnlyList<Due> Dues,
    decimal Overdue,
    Due? NextDue,
    decimal FamilyCredit,
    UndatedDue? DueDateNotDecided,
    IReadOnlyList<Flag> Flags,
    DateOnly? LastEntryOn)
{
    public static Response From(Guid learner, StatementOfAccount s, IEnumerable<LedgerProblem> problems, DateOnly? lastEntryOn, IReadOnlySet<string> acceptedReceipts) => new(
        learner,
        s.SchoolYear.ToString(),
        s.AsOf,
        [.. s.Lines.Select(l => Line.From(l, acceptedReceipts.Contains(l.Entry.Id)))],
        s.Closing.Family.Pesos,
        s.Closing.Subsidy.Pesos,
        s.EarlierYears.Family.Pesos,
        s.EarlierYears.Subsidy.Pesos,
        Learners.Statement.Totals.From(s.Totals),
        [.. s.Subsidies.Select(p => new Program(p.Code, p.Credited.Pesos, p.Received.Pesos, p.Returned.Pesos, p.Owes.Pesos))],
        [.. s.Dues.Select(d => new Due(d.Due.DueDate, d.Remaining.Pesos))],
        s.Overdue.Pesos,
        s.NextDue is { } next ? new Due(next.DueDate, next.Amount.Pesos) : null,
        s.FamilyCredit.Pesos,
        s.DueDateNotDecided is { } undecided ? new UndatedDue(undecided.Remaining.Pesos, UndecidedDue.Message) : null,
        Flag.From(problems.Where(p => !p.Blocks)),
        lastEntryOn);
}

internal sealed record Line(
    Guid EntryId, DateOnly Date, string Reference, string Kind, string Description, decimal Amount,
    decimal FamilyEffect, decimal FamilyBalance, decimal SubsidyEffect, decimal SubsidyBalance, bool IsVoided, bool AcceptedUsedReceipt)
{
    public static Line From(StatementLine line, bool acceptedUsedReceipt) => new(
        Guid.Parse(line.Entry.Id), line.Entry.Date, line.Entry.Reference, line.Entry.Kind.ToString(), line.Entry.Description,
        line.Entry.Amount.Pesos, line.Effect.Family.Pesos, line.Balance.Family.Pesos, line.Effect.Subsidy.Pesos,
        line.Balance.Subsidy.Pesos, line.IsVoided, acceptedUsedReceipt);
}

/// <summary>Totals by kind, with voided entries left out.</summary>
internal sealed record Totals(
    decimal Charges, decimal Discounts, decimal SubsidyCredits, decimal FamilyPayments, decimal FamilyRefunds,
    decimal SubsidyPayments, decimal SubsidyRefunds)
{
    public static Totals From(StatementTotals t) => new(
        t.Charges.Pesos, t.Discounts.Pesos, t.SubsidyCredits.Pesos, t.FamilyPayments.Pesos, t.FamilyRefunds.Pesos,
        t.SubsidyPayments.Pesos, t.SubsidyRefunds.Pesos);
}

internal sealed record Program(string Code, decimal Credited, decimal Received, decimal Returned, decimal Owes);

internal sealed record Due(DateOnly DueOn, decimal Remaining);

/// <summary>Owed again because a subsidy was withdrawn, and never overdue while the school has set no date for it.</summary>
internal sealed record UndatedDue(decimal Remaining, string Message);
