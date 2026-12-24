using PhSchool.Rules.Model;

namespace PhSchool.Rules.Ledger;

/// <summary>
/// One posted entry and the balance after it. A voided entry keeps its own effect, and the void below it
/// takes that effect back.
/// </summary>
public sealed record StatementLine(LedgerEntry Entry, AccountBalance Effect, AccountBalance Balance, bool IsVoided);

/// <summary>Totals by kind with voided entries left out.</summary>
public sealed record StatementTotals(
    Centavos Charges,
    Centavos Discounts,
    Centavos SubsidyCredits,
    Centavos FamilyPayments,
    Centavos FamilyRefunds,
    Centavos SubsidyPayments,
    Centavos SubsidyRefunds)
{
    public Centavos FamilyOwes => Charges - Discounts - SubsidyCredits - FamilyPayments + FamilyRefunds;

    public Centavos SubsidyOwes => SubsidyCredits - SubsidyPayments + SubsidyRefunds;
}

public sealed record SubsidyAccount(string Code, Centavos Credited, Centavos Received, Centavos Returned)
{
    public Centavos Owes => Credited - Received + Returned;
}

public sealed record NextDue(DateOnly DueDate, Centavos Amount);

/// <summary>A learner's account for one school year as of a date.</summary>
public sealed record StatementOfAccount(
    string LearnerId,
    SchoolYear SchoolYear,
    DateOnly AsOf,
    IReadOnlyList<StatementLine> Lines,
    AccountBalance Closing,
    AccountBalance EarlierYears,
    StatementTotals Totals,
    IReadOnlyList<SubsidyAccount> Subsidies,
    IReadOnlyList<DueStatus> Dues,
    Centavos Overdue,
    NextDue? NextDue,
    Centavos FamilyCredit,
    Centavos? DifferenceFromPlan)
{
    /// <summary>
    /// What the family owes again because a subsidy was withdrawn, while the school has not said when it
    /// falls due. It is part of the closing balance and never of the overdue amount. Null when there is none.
    /// </summary>
    public UndecidedDue? DueDateNotDecided { get; init; }
}

public static class Statements
{
    /// <summary>
    /// Builds the statement, or refuses if the learner's entries are not a valid ledger. Pass the whole
    /// ledger, or all of the learner's entries, in the order they were posted.
    /// <para>
    /// With a plan, the family owes the instalments. Net charges above the plan are due on the date of the
    /// last charge, and net charges below it reduce the oldest dues first, like a payment. Without a plan
    /// each charge is due on its own date.
    /// </para>
    /// <para>
    /// A withdrawn subsidy does not change those dues. The amount it puts back on the family is a due of its
    /// own, dated by <paramref name="restoredSubsidy"/>. Without that policy it has no date, and the
    /// statement says so in <see cref="StatementOfAccount.DueDateNotDecided"/> and with a flag.
    /// </para>
    /// </summary>
    public static LedgerResult<StatementOfAccount> Build(
        IEnumerable<LedgerEntry> entries,
        string learnerId,
        SchoolYear schoolYear,
        DateOnly asOf,
        InstalmentPlan? plan = null,
        RestoredSubsidyPolicy? restoredSubsidy = null)
    {
        List<LedgerEntry> mine = [.. entries.Where(entry => entry.LearnerId == learnerId)];
        List<LedgerProblem> problems = [.. LedgerCheck.Check(mine), .. CheckPlan(plan)];
        if (problems.Any(problem => problem.Blocks))
        {
            return new LedgerResult<StatementOfAccount>(null, problems);
        }

        List<LedgerEntry> posted = [.. mine.Where(entry => entry.Date <= asOf).OrderBy(entry => entry.Date)];
        List<StatementLine> earlier = BuildLines(posted.Where(entry => entry.SchoolYear.StartYear < schoolYear.StartYear));
        List<StatementLine> lines = BuildLines(posted.Where(entry => entry.SchoolYear == schoolYear));
        List<LedgerEntry> live = [.. LiveEntries(lines.Select(line => line.Entry))];
        StatementTotals totals = Total(live);
        List<DueItem> restored = RestoredSubsidies.Dues(lines, NetCharges(totals) + totals.FamilyRefunds, restoredSubsidy);
        (List<DueItem> dues, Centavos credit) = DuesAndCredit(live, totals, plan, Sum(restored, due => due.Amount));
        Allocation allocation = Allocations.OldestDueFirst([.. dues, .. restored], [new CreditItem("account", credit)]);
        List<DueStatus> dated = [.. allocation.Dues.Where(due => restoredSubsidy is not null || !restored.Contains(due.Due))];
        Centavos undecided = Sum(allocation.Dues, due => due.Remaining) - Sum(dated, due => due.Remaining);
        if (undecided > Centavos.Zero)
        {
            problems.Add(new LedgerProblem(LedgerCodes.RestoredDueDateNotDecided, false, UndecidedDue.Message));
        }

        var statement = new StatementOfAccount(
            learnerId,
            schoolYear,
            asOf,
            lines,
            ClosingOf(lines),
            ClosingOf(earlier),
            totals,
            SubsidyAccounts(live),
            dated,
            Sum(dated.Where(due => due.Due.DueDate < asOf), due => due.Remaining),
            FindNextDue(dated, asOf),
            allocation.CreditLeft,
            plan is null ? null : NetCharges(totals) - plan.Total)
        {
            DueDateNotDecided = undecided > Centavos.Zero ? new UndecidedDue(undecided) : null,
        };
        return new LedgerResult<StatementOfAccount>(statement, problems);
    }

    private static IEnumerable<LedgerProblem> CheckPlan(InstalmentPlan? plan)
    {
        if (plan is null)
        {
            yield break;
        }

        IEnumerable<Centavos> amounts = plan.Instalments.Select(instalment => instalment.Amount);
        if (amounts.Any(amount => amount.IsNegative) || !LedgerLimits.CanAddUp(amounts))
        {
            yield return new LedgerProblem(LedgerCodes.PlanInvalid, true, "The payment plan has an amount below zero or more than the system can hold.");
        }
    }

    /// <summary>The entries that still count: no voids and nothing that a void cancelled.</summary>
    public static IEnumerable<LedgerEntry> LiveEntries(IEnumerable<LedgerEntry> entries)
    {
        List<LedgerEntry> all = [.. entries];
        HashSet<string> voided = VoidedIds(all);
        return all.Where(entry => entry.Kind != LedgerEntryKind.Void && !voided.Contains(entry.Id));
    }

    private static HashSet<string> VoidedIds(IEnumerable<LedgerEntry> entries) =>
        entries.Where(entry => entry.Kind == LedgerEntryKind.Void).Select(entry => entry.VoidsEntryId!).ToHashSet(StringComparer.Ordinal);

    private static List<StatementLine> BuildLines(IEnumerable<LedgerEntry> entries)
    {
        List<LedgerEntry> all = [.. entries];
        HashSet<string> voided = VoidedIds(all);
        var effects = new Dictionary<string, AccountBalance>(StringComparer.Ordinal);
        var lines = new List<StatementLine>();
        AccountBalance balance = default;
        foreach (LedgerEntry entry in all)
        {
            AccountBalance effect = entry.Kind == LedgerEntryKind.Void ? -effects[entry.VoidsEntryId!] : EffectOf(entry);
            effects[entry.Id] = effect;
            balance += effect;
            lines.Add(new StatementLine(entry, effect, balance, voided.Contains(entry.Id)));
        }

        return lines;
    }

    private static AccountBalance EffectOf(LedgerEntry entry)
    {
        bool family = entry.SubsidyCode is null;
        return entry.Kind switch
        {
            LedgerEntryKind.Charge => new AccountBalance(entry.Amount, Centavos.Zero),
            LedgerEntryKind.Discount => new AccountBalance(-entry.Amount, Centavos.Zero),
            LedgerEntryKind.SubsidyCredit => new AccountBalance(-entry.Amount, entry.Amount),
            LedgerEntryKind.Payment when family => new AccountBalance(-entry.Amount, Centavos.Zero),
            LedgerEntryKind.Payment => new AccountBalance(Centavos.Zero, -entry.Amount),
            LedgerEntryKind.Refund when family => new AccountBalance(entry.Amount, Centavos.Zero),
            LedgerEntryKind.Refund => new AccountBalance(Centavos.Zero, entry.Amount),
            _ => throw new ArgumentOutOfRangeException(nameof(entry), "This kind of entry has no effect of its own."),
        };
    }

    private static StatementTotals Total(List<LedgerEntry> live)
    {
        Centavos Of(LedgerEntryKind kind, bool? family = null) => Sum(
            live.Where(entry => entry.Kind == kind && (family is null || family == entry.SubsidyCode is null)),
            entry => entry.Amount);

        return new StatementTotals(
            Of(LedgerEntryKind.Charge),
            Of(LedgerEntryKind.Discount),
            Of(LedgerEntryKind.SubsidyCredit),
            Of(LedgerEntryKind.Payment, family: true),
            Of(LedgerEntryKind.Refund, family: true),
            Of(LedgerEntryKind.Payment, family: false),
            Of(LedgerEntryKind.Refund, family: false));
    }

    private static List<SubsidyAccount> SubsidyAccounts(List<LedgerEntry> live) =>
        [.. live
            .Where(entry => entry.SubsidyCode is not null)
            .GroupBy(entry => entry.SubsidyCode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderBy(program => program.Key, StringComparer.OrdinalIgnoreCase)
            .Select(program => new SubsidyAccount(
                program.Key,
                Sum(program.Where(entry => entry.Kind == LedgerEntryKind.SubsidyCredit), entry => entry.Amount),
                Sum(program.Where(entry => entry.Kind == LedgerEntryKind.Payment), entry => entry.Amount),
                Sum(program.Where(entry => entry.Kind == LedgerEntryKind.Refund), entry => entry.Amount)))];

    private static Centavos NetCharges(StatementTotals totals) => totals.Charges - totals.Discounts - totals.SubsidyCredits;

    /// <summary>
    /// Dues less credit, with the restored subsidy added, is always the family balance, so no centavo can
    /// drop out between the two.
    /// </summary>
    private static (List<DueItem> Dues, Centavos Credit) DuesAndCredit(
        List<LedgerEntry> live,
        StatementTotals totals,
        InstalmentPlan? plan,
        Centavos restored)
    {
        Centavos owedOnDues = totals.FamilyOwes - restored;
        List<DueItem> dues = plan is null
            ? [.. live
                .Where(entry => entry.Kind == LedgerEntryKind.Charge)
                .Select(entry => new DueItem(entry.Id, entry.Description, entry.Date, entry.Amount))]
            : [.. plan.Instalments.Select(ToDue)];
        Centavos credit = Sum(dues, due => due.Amount) - owedOnDues;

        Centavos abovePlan = plan is null ? Centavos.Zero : NetCharges(totals) - restored - plan.Total;
        if (abovePlan > Centavos.Zero)
        {
            DateOnly lastCharge = live.Where(entry => entry.Kind == LedgerEntryKind.Charge).Max(entry => entry.Date);
            dues.Add(new DueItem("above-plan", "Charges not in the plan", lastCharge, abovePlan));
            credit += abovePlan;
        }

        if (credit.IsNegative)
        {
            DateOnly lastRefund = live.Where(entry => entry.Kind == LedgerEntryKind.Refund && entry.SubsidyCode is null).Max(entry => entry.Date);
            dues.Add(new DueItem("over-refund", "Refunds above the credit available", lastRefund, -credit));
            credit = Centavos.Zero;
        }

        return (dues, credit);
    }

    private static DueItem ToDue(Instalment instalment) => new(
        $"instalment-{instalment.Number}",
        instalment.Number == 0 ? "Down payment" : $"Instalment {instalment.Number}",
        instalment.DueDate,
        instalment.Amount);

    private static NextDue? FindNextDue(IReadOnlyList<DueStatus> dues, DateOnly asOf)
    {
        List<DueStatus> coming = [.. dues.Where(due => due.Due.DueDate >= asOf && due.Remaining > Centavos.Zero)];
        if (coming.Count == 0)
        {
            return null;
        }

        DateOnly date = coming.Min(due => due.Due.DueDate);
        return new NextDue(date, Sum(coming.Where(due => due.Due.DueDate == date), due => due.Remaining));
    }

    private static AccountBalance ClosingOf(List<StatementLine> lines) => lines.Count == 0 ? default : lines[^1].Balance;

    private static Centavos Sum<T>(IEnumerable<T> items, Func<T, Centavos> amount) =>
        items.Aggregate(Centavos.Zero, (sum, item) => sum + amount(item));
}
