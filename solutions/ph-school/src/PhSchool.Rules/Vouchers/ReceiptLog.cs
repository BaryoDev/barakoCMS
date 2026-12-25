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
    Func<Centavos, string> Action)
{
    /// <summary>These lines say paid, and the account has nothing for them.</summary>
    public bool IsNotPosted { get; init; }
}

/// <summary>Turns the same mistake on every line of one bill into one finding, because it has one cause.</summary>
internal sealed class ReceiptLog(VoucherIndex index, FindingLog log)
{
    private const int EnoughToBlameTheBill = 5;

    private readonly List<Receipt> _found = [];

    public void Add(Receipt receipt) => _found.Add(receipt);

    public bool IsAbout(string learner, string programme) => _found.Exists(r => r.Learner.LearnerId == learner && r.Lines[0].ProgrammeId == programme);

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
            if (all.Count >= EnoughToBlameTheBill && all.Count == inThatState && !all.TrueForAll(r => r.IsNotPosted))
            {
                AddForTheBill(same.Key.BillingId, all);
                continue;
            }

            foreach (Receipt r in all.Except(AddForSome(same.Key.BillingId, all)))
            {
                log.Add(r.Code, r.Severity, [.. Ref.Lines(r.Lines), Ref.Learner(r.Learner.LearnerId), .. Ref.Payments(r.Account)], r.Problem, r.Evidence, r.Action(r.Amount));
            }
        }

        receipts.Report(_found.Select(r => (r.Learner.LearnerId, r.Lines[0].ProgrammeId)));
    }

    /// <summary>The learners of a bill who have the same thing wrong in the same way, which is one slip and not one for each.</summary>
    private List<Receipt> AddForSome(string billing, List<Receipt> all)
    {
        List<Receipt> said = [];
        if (all[0].Code is VoucherCodes.PaidShort or VoucherCodes.PaidTooMuch)
        {
            foreach (List<Receipt> same in all.GroupBy(r => r.Amount).Select(g => g.ToList()).Where(g => g.Count > 1))
            {
                Centavos total = new(same.Sum(r => r.Amount.Value));
                Add(same, $"{same.Count} learners of bill {billing} were paid {(all[0].Code == VoucherCodes.PaidShort ? "less" : "more")} than was billed, by the same amount.", $"Each is off by PHP {same[0].Amount}, and together that is PHP {total}. For example: {same[0].Evidence}", same[0].Action(total));
            }
        }
        else if (all[0].Code == VoucherCodes.PaymentDiffers && all.Where(r => r.IsNotPosted).ToList() is { Count: >= EnoughToBlameTheBill } notThere)
        {
            Add(
                notThere,
                $"Bill {billing} is marked paid, and {notThere.Count} learners on it do not have that payment on the account.",
                $"Together PHP {new Centavos(notThere.Sum(r => r.Amount.Value))} is not there. For example: {notThere[0].Evidence}",
                "Look whether the payment is still being posted, and post the rest from the payment advice. If it was all posted, look for the money under other learners or as payments of the families, and correct those entries.");
        }

        return said;

        void Add(List<Receipt> of, string problem, string evidence, string action)
        {
            said.AddRange(of);
            log.Add(of[0].Code, of[0].Severity, [Ref.Billing(billing), .. of.SelectMany(r => Ref.Lines(r.Lines).Append(Ref.Learner(r.Learner.LearnerId)).Concat(Ref.Payments(r.Account)))], problem, evidence, action);
        }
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
