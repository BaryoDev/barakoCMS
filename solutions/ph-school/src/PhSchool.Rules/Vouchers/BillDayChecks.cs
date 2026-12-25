namespace PhSchool.Rules.Vouchers;

/// <summary>Days on a bill that look out of order. No rule was read that forbids them, so these are questions.</summary>
internal sealed class BillDayChecks(VoucherIndex index, FindingLog log, GrantChecks grants, Receipts receipts)
{
    private const string Ask = "Check the days. If they are right, ask the programme office.";
    private const int Shown = 5;

    private readonly ILookup<string, VoucherBillingLine> _sent = index.LiveLines
        .Where(l => l.Status != BillingLineStatus.Draft)
        .ToLookup(l => l.BillingId, StringComparer.Ordinal);

    private readonly ILookup<string, string> _billsOf = index.LiveLines
        .Where(l => l.Status != BillingLineStatus.Draft)
        .ToLookup(l => l.LearnerId, l => l.BillingId, StringComparer.Ordinal);

    public void Report()
    {
        ReportAwardsToCome();
        ILookup<(string Learner, string Programme), VoucherGrant?> grantOf = grants.Claims().ToLookup(c => (c.Learner.LearnerId, c.Programme), c => index.GrantFor(c.Learner, c.Programme));
        foreach (BillingReceivable bill in (index.Records.Receivables ?? []).DistinctBy(b => b.BillingId).OrderBy(b => b.BillingId, StringComparer.Ordinal))
        {
            if (bill.BilledOn is not { } billed || ReceiptChecks.IsBeforeTheYear(billed, index.Year))
            {
                continue;
            }

            List<VoucherBillingLine> lines = [.. _sent[bill.BillingId]];
            if (lines.Max(index.CutOffFor) is { } cutOff && billed < cutOff && EarlierBillOfTheSame(bill.BillingId, billed, lines) is { } earlier)
            {
                ReportMaybeOneBill(earlier, bill.BillingId, billed, cutOff);
            }
            else if (lines.Max(index.CutOffFor) is { } missed && billed < missed)
            {
                log.Add(
                    VoucherCodes.BillBeforeCutOff,
                    FindingSeverity.Info,
                    [Ref.Billing(bill.BillingId)],
                    $"Bill {bill.BillingId} was made before the cut-off it bills for.",
                    $"It was made on {Text.Day(billed)}, and the cut-off is {Text.Day(missed)}. A learner can still leave in between. No official text that was read here says whether a bill may be made that early.",
                    Ask);
            }

            ReportAwardedLater(bill.BillingId, billed, [.. lines.SelectMany(l => grantOf[(l.LearnerId, l.ProgrammeId)]).OfType<VoucherGrant>().Where(g => g.AwardedOn > billed && !IsToCome(g)).DistinctBy(g => g.Id)]);
        }
    }

    private bool IsToCome(VoucherGrant grant) => grant.AwardedOn > index.Records.AsOf;

    private void ReportAwardsToCome()
    {
        List<VoucherGrant> toCome = [.. index.Grants.Where(g => g.Status != GrantStatus.Pending && IsToCome(g)).OrderBy(g => g.LearnerId, StringComparer.Ordinal)];
        if (toCome.Count > 0)
        {
            log.Add(
                VoucherCodes.DateNotPossible,
                FindingSeverity.Warning,
                [.. toCome.Select(Ref.Grant), .. toCome.Select(g => Ref.Learner(g.LearnerId))],
                $"{Text.Count(toCome.Count, "grant")} {Text.Verb(toCome.Count, "has an award date", "have award dates")} after the day of this check.",
                $"{Text.List([.. toCome.Select(g => $"{g.LearnerId}: {Text.Day(g.AwardedOn!.Value)}")], Shown)}, and today is {Text.Day(index.Records.AsOf!.Value)}.",
                "Check the date on the award notice and correct the grant.");
        }
    }

    /// <summary>A bill before this one with the same learners and another instalment, when this one is not reported as a repeat.</summary>
    private string? EarlierBillOfTheSame(string billing, DateOnly billed, List<VoucherBillingLine> lines)
    {
        if (index.Repeated.Found.Any(r => r.LaterBill == billing))
        {
            return null;
        }

        int learners = lines.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
        HashSet<string> alsoThere = [.. lines.SelectMany(l => _billsOf[l.LearnerId])];
        return (learners < 2 ? [] : index.Records.Receivables ?? [])
            .Where(b => alsoThere.Contains(b.BillingId) && b.BillingId != billing && b.BilledOn < billed)
            .OrderByDescending(b => b.BilledOn)
            .ThenBy(b => b.BillingId, StringComparer.Ordinal)
            .Select(b => b.BillingId)
            .FirstOrDefault(id =>
            {
                ILookup<(string, string), VoucherBillingLine> there = _sent[id].ToLookup(l => (l.LearnerId, l.ProgrammeId));
                int shared = lines.Where(l => there[(l.LearnerId, l.ProgrammeId)].Any(other => !RepeatedBills.BillTheSamePart(l, other))).Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
                return shared >= RepeatedBills.EnoughToBlameTheBill || (shared > 1 && shared == learners);
            });
    }

    private void ReportMaybeOneBill(string earlier, string later, DateOnly billed, DateOnly cutOff)
    {
        log.Add(
            VoucherCodes.MaybeOneBillTwice,
            FindingSeverity.Warning,
            [Ref.Billing(earlier), Ref.Billing(later), .. _sent[later].Select(l => Ref.Learner(l.LearnerId))],
            $"Bill {later} has the learners of bill {earlier} and was made before the cut-off it bills for.",
            $"It was made on {Text.Day(billed)}, and the cut-off is {Text.Day(cutOff)}, so it may be bill {earlier} made a second time with another instalment number.{receipts.OnTwoBills(earlier, later, [.. _sent[later]])}",
            $"Look at the two bills and at the programme's list of who and what each one pays for. If bill {later} really is for its own instalment, ask the programme office whether it may be made that early. If it is the first bill again, cancel its lines, and ask the programme office before any money is sent back.");
    }

    private void ReportAwardedLater(string billingId, DateOnly billed, List<VoucherGrant> later)
    {
        if (later.Count == 0)
        {
            return;
        }

        log.Add(
            VoucherCodes.GrantAfterBill,
            FindingSeverity.Info,
            [Ref.Billing(billingId), .. later.Select(Ref.Grant), .. later.Select(g => Ref.Learner(g.LearnerId))],
            $"{Text.Count(later.Count, "learner")} on bill {billingId} {Text.Verb(later.Count, "has a grant that was", "have grants that were")} awarded after the bill was made.",
            $"The bill was made on {Text.Day(billed)}. {Text.List([.. later.OrderBy(g => g.LearnerId, StringComparer.Ordinal).Select(g => $"{g.LearnerId}: awarded on {Text.Day(g.AwardedOn!.Value)}")], Shown)}. "
            + "No official text that was read here says whether such a grant may be on that bill.",
            Ask);
    }
}
