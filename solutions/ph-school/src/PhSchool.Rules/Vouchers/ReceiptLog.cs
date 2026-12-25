namespace PhSchool.Rules.Vouchers;

/// <summary>One thing wrong with the money received for one learner.</summary>
/// <remarks>
/// <para><c>Amount</c>: By how much, zero when the mistake is a date.</para>
/// <para><c>Action</c>: What to do, given the amount for one learner or for all of them.</para>
/// </remarks>
internal sealed record Receipt(
    string Code,
    FindingSeverity Severity,
    LearnerCase Learner,
    IReadOnlyList<VoucherBillingLine> Lines,
    IReadOnlyList<SubsidyPayment> Account,
    Centavos Amount,
    string Problem,
    string Evidence,
    Func<Centavos, string> Action);

/// <summary>Turns the same mistake on every line of one bill into one finding, because it has one cause.</summary>
internal sealed class ReceiptLog(VoucherIndex index, FindingLog log)
{
    private const int EnoughToBlameTheBill = 5;

    private readonly List<Receipt> _found = [];

    public void Add(Receipt receipt) => _found.Add(receipt);

    /// <summary>Drops what a bill marked paid already says about its own lines.</summary>
    public void CoverNotMarked(IReadOnlyList<VoucherBillingLine> lines)
    {
        HashSet<string> ids = [.. lines.Select(l => l.Id)];
        _found.RemoveAll(r => r.Code == VoucherCodes.NotMarkedPaid && r.Lines.All(l => ids.Contains(l.Id)) && r.Lines.Sum(l => l.Amount.Value) == r.Amount.Value);
    }

    public void Finish(Receipts receipts)
    {
        ILookup<string, VoucherBillingLine> lines = index.OpenCases.SelectMany(c => c.Lines).ToLookup(l => l.BillingId, StringComparer.Ordinal);
        foreach (var same in _found.GroupBy(r => (r.Code, r.Lines[0].BillingId)))
        {
            List<Receipt> all = [.. same];
            HashSet<BillingLineStatus> states = [.. all.SelectMany(r => r.Lines).Select(l => l.Status)];
            int inThatState = lines[same.Key.BillingId].Where(l => states.Contains(l.Status)).Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
            if (all.Count >= EnoughToBlameTheBill && all.Count == inThatState)
            {
                AddForTheBill(same.Key.BillingId, all);
                continue;
            }

            foreach (Receipt r in all)
            {
                log.Add(r.Code, r.Severity, [.. Ref.Lines(r.Lines), Ref.Learner(r.Learner.LearnerId), .. Ref.Payments(r.Account)], r.Problem, r.Evidence, r.Action(r.Amount));
            }
        }

        receipts.Report(_found.Select(r => (r.Learner.LearnerId, r.Lines[0].ProgrammeId)));
    }

    private void AddForTheBill(string billing, List<Receipt> all)
    {
        Centavos total = new(all.Sum(r => r.Amount.Value));
        if (all[0].Code == VoucherCodes.PaidShort)
        {
            AddShortForTheBill(billing, all, total);
            return;
        }

        string together = total == Centavos.Zero ? string.Empty : $" Together that is PHP {total}.";
        log.Add(
            all[0].Code,
            all[0].Severity,
            [Ref.Billing(billing), .. all.SelectMany(r => Ref.Lines(r.Lines).Append(Ref.Learner(r.Learner.LearnerId)))],
            $"One mistake is on all {all.Count} learners of bill {billing}, so it is probably in the bill.",
            $"For example: {all[0].Problem} {all[0].Evidence}{together}",
            all[0].Action(total));
    }

    /// <summary>A programme that pays every learner of a bill less has probably paid a part, so the bill itself is not blamed.</summary>
    private void AddShortForTheBill(string billing, List<Receipt> all, Centavos total)
    {
        List<(long Billed, long Received)> sums = [.. all.Select(r => (r.Lines.Sum(l => l.Amount.Value), r.Lines.Sum(l => l.ReceivedAmount?.Value ?? 0)))];
        (long billed, long received) = sums[0];
        bool isSame = sums.TrueForAll(s => s.Received == received || Math.Abs((s.Received * billed) - (received * s.Billed)) <= billed);
        log.Add(
            VoucherCodes.PaidShort,
            all[0].Severity,
            [Ref.Billing(billing), .. all.SelectMany(r => Ref.Lines(r.Lines).Append(Ref.Learner(r.Learner.LearnerId)))],
            $"The programme paid less than was billed for all {all.Count} learners of bill {billing}.",
            $"For example: {all[0].Evidence} Together that is PHP {total}." + (isSame ? " Every learner got the same amount or share, so it may be a first part." : string.Empty),
            $"Look at the payment advice of the programme. If it is a first part, add the rest to each line when it comes. If not, ask the programme office why PHP {total} is missing. The families are not billed for it until that is known.");
    }
}
