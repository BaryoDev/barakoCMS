using System.Globalization;
using PhSchool.Module.Features;
using PhSchool.Rules;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>The first and last date an entry of a school year may carry, and who said so.</summary>
internal sealed record PostingWindow(DateOnly From, DateOnly Until, RuleSource Source)
{
    /// <summary>One year before the school year to two years after it, for a school that set nothing in <c>PostFrom</c> and <c>PostUntil</c>.</summary>
    public static PostingWindow For(SchoolYear year, DateOnly? from, DateOnly? until) => new(
        from ?? new DateOnly(year.StartYear - 1, 6, 1),
        until ?? new DateOnly(year.StartYear + 3, 5, 31),
        new RuleSource(
            "Our reading: a fee is seldom paid more than a year early or two years late. A school may set other dates for the year.", null, null,
            from is null || until is null ? RuleStatus.Assumption : RuleStatus.SchoolPolicy));
}

/// <summary>What stops a slip of the hand, on top of the rules that keep a ledger whole.</summary>
internal static class PostingRules
{
    public const string DateOutside = "ledger.date.outside";
    public const string DateToCome = "ledger.date.future";
    public const string RefundAbovePaid = "ledger.refund.more-than-paid";
    public const string RefundAboveCredit = "ledger.refund.more-than-credit";
    public const string RefundTooEarly = "ledger.refund.before-payment";
    public const string TooLarge = "ledger.amount.too-large";

    /// <summary>Ours: more than any school charges one learner, so above it a digit was typed too many.</summary>
    public static readonly Centavos MostOfOneEntry = Centavos.FromPesos(100_000_000m);

    /// <summary>A void has the amount of what it cancels, which may be older than this limit.</summary>
    public static IEnumerable<LedgerProblem> OfAmount(LedgerEntry entry) => entry.Kind != LedgerEntryKind.Void && entry.Amount > MostOfOneEntry
        ? [new LedgerProblem(TooLarge, true, $"One entry is at most {MostOfOneEntry.Pesos.ToString("N0", CultureInfo.InvariantCulture)} pesos.")]
        : [];

    /// <summary>A void may carry the date of what it cancels, or an entry dated by mistake could never be taken back.</summary>
    public static IEnumerable<LedgerProblem> OfDate(LedgerEntry entry, IReadOnlyList<LedgerEntry> posted, PostingWindow window, DateOnly today)
    {
        var target = entry.Kind == LedgerEntryKind.Void ? posted.FirstOrDefault(e => e.Id == entry.VoidsEntryId)?.Date : null;
        if ((entry.Date < window.From || entry.Date > window.Until) && entry.Date != target)
        {
            yield return new LedgerProblem(
                DateOutside, true,
                $"The date is not one for school year {entry.SchoolYear}. Entries of that year are dated from {window.From.InWords()} to {window.Until.InWords()}.");
        }
        else if (entry.Date > today)
        {
            yield return new LedgerProblem(DateToCome, false, "The date is later than today.");
        }
    }

    /// <summary>Money given back against money paid, for the family or for one programme, over all school years.</summary>
    public static IEnumerable<LedgerProblem> OfRefund(LedgerEntry entry, IReadOnlyList<LedgerEntry> posted)
    {
        if (entry.Kind == LedgerEntryKind.Refund)
        {
            var left = LeftOf(entry, posted);
            if (entry.Amount > left)
            {
                yield return new LedgerProblem(RefundAbovePaid, true, "The refund is more than what was paid, less what was already given back.");
            }
            else if (IsBeforeItsPayment(entry, posted))
            {
                yield return new LedgerProblem(RefundTooEarly, true, "The refund is dated before the money it gives back was paid.");
            }
            else if (entry.Amount > left - OwedBy(entry, posted))
            {
                yield return new LedgerProblem(RefundAboveCredit, false, "The refund is more than the credit on the account, so the difference is owed again.");
            }
        }
        else if (entry.Kind == LedgerEntryKind.Void
            && posted.FirstOrDefault(e => e.Id == entry.VoidsEntryId) is { Kind: LedgerEntryKind.Payment } payment
            && LeftOf(payment, [.. posted, entry]).IsNegative)
        {
            yield return new LedgerProblem(RefundAbovePaid, false, "Without this payment more was given back than was paid. Look at the refund as well.");
        }
    }

    /// <summary>Whether on some day more would have been given back than had been paid by then.</summary>
    private static bool IsBeforeItsPayment(LedgerEntry refund, IReadOnlyList<LedgerEntry> posted)
    {
        List<LedgerEntry> refunds = [.. Statements.LiveEntries(posted).Where(e => e.Kind == LedgerEntryKind.Refund && e.Date > refund.Date && IsSamePayer(e, refund))];
        return refunds.Select(e => e.Date).Append(refund.Date).Distinct().Any(day =>
            LeftOf(refund, [.. Statements.LiveEntries(posted).Where(e => e.Date <= day)]) < refund.Amount);
    }

    private static Centavos LeftOf(LedgerEntry payer, IReadOnlyList<LedgerEntry> posted) =>
        SumOf(payer, posted, LedgerEntryKind.Payment) - SumOf(payer, posted, LedgerEntryKind.Refund);

    /// <summary>What the payer owed before any payment: the fees less discounts and subsidies, or the subsidy a programme was credited with.</summary>
    private static Centavos OwedBy(LedgerEntry payer, IReadOnlyList<LedgerEntry> posted)
    {
        if (payer.SubsidyCode is not null)
        {
            return SumOf(payer, posted, LedgerEntryKind.SubsidyCredit);
        }

        List<LedgerEntry> live = [.. Statements.LiveEntries(posted)];
        return Sum(live.Where(e => e.Kind == LedgerEntryKind.Charge)) - Sum(live.Where(e => e.Kind is LedgerEntryKind.Discount or LedgerEntryKind.SubsidyCredit));
    }

    private static Centavos SumOf(LedgerEntry payer, IReadOnlyList<LedgerEntry> posted, LedgerEntryKind kind) =>
        Sum(Statements.LiveEntries(posted).Where(e => e.Kind == kind && IsSamePayer(e, payer)));

    private static bool IsSamePayer(LedgerEntry one, LedgerEntry other) =>
        string.Equals(one.SubsidyCode?.Trim(), other.SubsidyCode?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static Centavos Sum(IEnumerable<LedgerEntry> entries) => entries.Aggregate(Centavos.Zero, (sum, e) => sum + e.Amount);
}
