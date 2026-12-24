using PhSchool.Rules;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>Loads one learner's entries, asks the ledger rules, and words the answer.</summary>
internal static class Accounts
{
    public const string VoucherCode = "Voucher";

    public static StatementOfAccount Statement(DemoState state, string learnerId)
    {
        LedgerResult<StatementOfAccount> result = Statements.Build(state.Ledger, learnerId, state.Section.SchoolYear, state.Today, Plan(state, learnerId));
        return result.Value ?? throw new InvalidOperationException(string.Join(' ', result.Problems.Select(p => p.Message)));
    }

    public static AccountView View(DemoState state, string learnerId)
    {
        StatementOfAccount account = Statement(state, learnerId);
        Centavos suggested = account.Overdue > Centavos.Zero ? account.Overdue : account.NextDue?.Amount ?? Centavos.Zero;
        bool hasVoucher = account.Subsidies.Count > 0;
        return new AccountView(
            Say.FullName(state.Learners.First(l => l.Id == learnerId)),
            state.Files.First(f => f.LearnerId == learnerId).Plan,
            [.. account.Lines.Select(Row)],
            [.. account.Dues.Select(due => new InstalmentRow(due.Due.Label, due.Due.DueDate, due.Due.Amount.ToString(), due.Remaining.ToString(), Status(due, state.Today)))],
            Owed(account.Closing.Family),
            account.FamilyCredit > Centavos.Zero ? account.FamilyCredit.ToString() : null,
            (account.Totals.FamilyPayments - account.Totals.FamilyRefunds).ToString(),
            account.Overdue > Centavos.Zero ? account.Overdue.ToString() : null,
            suggested > Centavos.Zero ? suggested.ToString() : null,
            $"PR-{state.Ledger.Count + 1:0000}",
            [.. account.Subsidies.Select(s => new SubsidyRow(s.Code, s.Credited.ToString(), s.Received.ToString(), s.Owes.ToString(), s.Owes > Centavos.Zero))],
            Say.Source(state.Policy.FeeSource),
            hasVoucher ? Say.Source(state.Policy.VoucherSource) : null);
    }

    public static Change Pay(DemoState state, PaymentDraft draft)
    {
        if (Say.Pesos(draft.Amount, out Centavos amount) is { } problem)
        {
            return Change.Refused(new FieldError("amount", problem));
        }

        LedgerEntry payment = new(
            $"entry-{state.Ledger.Count + 1}",
            draft.LearnerId,
            state.Section.SchoolYear,
            state.Today,
            draft.Reference?.Trim() ?? "",
            LedgerEntryKind.Payment,
            amount,
            Say.Blank(draft.Method) ?? "Cash");
        return Post(state, payment, account =>
            $"Posted {amount}. The family now owes {Owed(account.Closing.Family)}."
            + (account.FamilyCredit > Centavos.Zero ? $" {account.FamilyCredit} is kept as credit." : ""));
    }

    public static Change VoidPayment(DemoState state, string entryId, string reason)
    {
        LedgerEntry target = state.Ledger.First(e => e.Id == entryId);
        string id = $"entry-{state.Ledger.Count + 1}";
        LedgerEntry entry = LedgerEntry.VoidOf(target, id, state.Today, $"VOID-{state.Ledger.Count + 1:0000}", reason.Trim());
        return Post(state, entry, account => $"Voided the payment of {target.Amount}. The family now owes {Owed(account.Closing.Family)}.");
    }

    private static Change Post(DemoState state, LedgerEntry entry, Func<StatementOfAccount, string> describe)
    {
        IReadOnlyList<LedgerProblem> problems = LedgerCheck.CheckAppend(state.Ledger, entry);
        if (problems.Any(p => p.Blocks))
        {
            return Change.Refused([.. problems.Where(p => p.Blocks).Select(p => new FieldError(FieldOf(p.Code), p.Message))]);
        }

        DemoState next = state with { Ledger = [.. state.Ledger, entry] };
        string flags = string.Concat(problems.Select(p => $" Please check: {p.Message}"));
        return Change.Done(next, describe(Statement(next, entry.LearnerId)) + flags, entry.LearnerId);
    }

    private static string FieldOf(string code) => code switch
    {
        LedgerCodes.ReferenceMissing => "reference",
        LedgerCodes.VoidReasonMissing => "reason",
        _ => "amount",
    };

    private static InstalmentPlan Plan(DemoState state, string learnerId)
    {
        SchoolPolicy policy = state.Policy;
        DateOnly enrolledOn = state.Enrolments.First(e => e.LearnerId == learnerId && e.Status == EnrolmentStatus.Enrolled).EnrolledOn!.Value;
        LedgerEntry[] live = [.. Statements.LiveEntries(state.Ledger.Where(e => e.LearnerId == learnerId))];
        Centavos total = Total(live, LedgerEntryKind.Charge) - Total(live, LedgerEntryKind.Discount) - Total(live, LedgerEntryKind.SubsidyCredit);
        if (state.Files.First(f => f.LearnerId == learnerId).Plan == PaymentPlan.Full)
        {
            return InstalmentPlan.Split(total, [enrolledOn], policy.Remainder);
        }

        DateOnly[] dates = [.. policy.MonthlyDueDates.Where(d => d >= enrolledOn)];
        return dates.Length == 0
            ? InstalmentPlan.Split(total, [enrolledOn], policy.Remainder)
            : InstalmentPlan.Split(total, dates, policy.Remainder, new DownPayment(enrolledOn, policy.DownPayment));
    }

    private static Centavos Total(IEnumerable<LedgerEntry> entries, LedgerEntryKind kind) =>
        entries.Where(e => e.Kind == kind).Aggregate(Centavos.Zero, (sum, e) => sum + e.Amount);

    private static StatementRow Row(StatementLine line)
    {
        LedgerEntry entry = line.Entry;
        bool isVoid = entry.Kind == LedgerEntryKind.Void;
        bool subsidyOnly = line.Effect.Family == Centavos.Zero && line.Effect.Subsidy != Centavos.Zero;
        return new StatementRow(
            entry.Id,
            entry.Date,
            $"{(isVoid ? "Void of " : "")}{entry.Description}{(entry.Kind is LedgerEntryKind.Payment or LedgerEntryKind.Void ? $", {entry.Reference}" : "")}",
            line.Effect.Family.ToString(),
            line.Balance.Family.ToString(),
            subsidyOnly ? entry.Amount.ToString() : null,
            entry.Reason,
            line.IsVoided,
            entry.Kind == LedgerEntryKind.Payment && !line.IsVoided && entry.SubsidyCode is null);
    }

    private static InstalmentStatus Status(DueStatus due, DateOnly today) =>
        due.Remaining == Centavos.Zero ? InstalmentStatus.Paid
        : due.Due.DueDate < today ? InstalmentStatus.Overdue
        : due.Paid > Centavos.Zero ? InstalmentStatus.PartlyPaid
        : InstalmentStatus.NotYetDue;

    private static string Owed(Centavos balance) => (balance.IsNegative ? Centavos.Zero : balance).ToString();
}
