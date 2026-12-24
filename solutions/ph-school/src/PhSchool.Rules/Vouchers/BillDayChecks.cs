namespace PhSchool.Rules.Vouchers;

/// <summary>Days on a bill that look out of order. No rule was read that forbids them, so these are questions.</summary>
internal sealed class BillDayChecks(VoucherIndex index, FindingLog log, GrantChecks grants)
{
    private const string Ask = "Check the days. If they are right, ask the programme office.";
    private const int Shown = 5;

    private readonly ILookup<string, VoucherBillingLine> _sent = index.LiveLines
        .Where(l => l.Status != BillingLineStatus.Draft)
        .ToLookup(l => l.BillingId, StringComparer.Ordinal);

    public void Report()
    {
        ILookup<(string Learner, string Programme), VoucherGrant?> grantOf = grants.Claims().ToLookup(c => (c.Learner.LearnerId, c.Programme), c => index.GrantFor(c.Learner, c.Programme));
        foreach (BillingReceivable bill in (index.Records.Receivables ?? []).DistinctBy(b => b.BillingId).OrderBy(b => b.BillingId, StringComparer.Ordinal))
        {
            if (bill.BilledOn is not { } billed)
            {
                continue;
            }

            List<VoucherBillingLine> lines = [.. _sent[bill.BillingId]];
            if (lines.Max(index.CutOffFor) is { } cutOff && billed < cutOff)
            {
                log.Add(
                    VoucherCodes.BillBeforeCutOff,
                    FindingSeverity.Info,
                    [Ref.Billing(bill.BillingId)],
                    $"Bill {bill.BillingId} was made before the cut-off it bills for.",
                    $"It was made on {Text.Day(billed)}, and the cut-off is {Text.Day(cutOff)}. A learner can still leave in between. No official text that was read here says whether a bill may be made that early.",
                    Ask);
            }

            ReportAwardedLater(bill.BillingId, billed, [.. lines.SelectMany(l => grantOf[(l.LearnerId, l.ProgrammeId)]).OfType<VoucherGrant>().Where(g => g.AwardedOn > billed).DistinctBy(g => g.Id)]);
        }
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
