namespace PhSchool.Rules.Vouchers;

/// <summary>
/// Money that is still here for lines that were cancelled. When a whole bill is cancelled that is one thing to settle
/// with the programme, so it is said once for the bill.
/// </summary>
internal sealed class CancelledPaidLines(FindingLog log)
{
    private readonly List<Entry> _found = [];

    public enum Rest
    {
        /// <summary>No other line of the learner has money.</summary>
        None,

        /// <summary>Another line is rightly paid and stays.</summary>
        Paid,

        /// <summary>Another line asks for the same part of the year again.</summary>
        AskedAgain,
    }

    /// <remarks>
    /// <para><c>Others</c>: The lines that <c>Rest</c> is about.</para>
    /// <para><c>Kept</c>: What came in for the cancelled lines and did not go back.</para>
    /// <para><c>Alone</c>: Says it for this learner only.</para>
    /// </remarks>
    public sealed record Entry(
        string Learner, IReadOnlyList<VoucherBillingLine> Lines, Rest Rest, IReadOnlyList<VoucherBillingLine> Others, Centavos Kept, IReadOnlyList<RecordRef> Records, Action Alone);

    public void Add(Entry entry) => _found.Add(entry);

    public void Finish()
    {
        foreach (List<Entry> same in _found.GroupBy(e => (e.Rest, BillsOf(e.Lines), BillsOf(e.Others))).Select(g => g.ToList()))
        {
            if (same.Count == 1)
            {
                same[0].Alone();
                continue;
            }

            Report(same);
        }
    }

    private static string BillsOf(IEnumerable<VoucherBillingLine> lines) => Text.Named("bill", lines.Select(l => l.BillingId));

    private void Report(List<Entry> same)
    {
        Centavos kept = new(same.Sum(e => e.Kept.Value));
        string cancelled = BillsOf(same[0].Lines);
        string others = BillsOf(same[0].Others);
        log.Add(
            VoucherCodes.PaidLineCancelled,
            same[0].Rest == Rest.AskedAgain ? FindingSeverity.Error : FindingSeverity.Warning,
            [.. same.SelectMany(e => e.Records), .. same.SelectMany(e => e.Lines).Select(l => Ref.Billing(l.BillingId))],
            $"The programme paid for {same.Count} learners on {cancelled}, and their lines are cancelled.",
            $"PHP {kept} that came for them is still here. {Text.Named("Learner", same.Select(e => e.Learner))}."
            + same[0].Rest switch
            {
                Rest.Paid => $" What was paid on {others} for the same learners stands.",
                Rest.AskedAgain => $" The same part of the year is billed again on {others}.",
                _ => string.Empty,
            },
            same[0].Rest switch
            {
                Rest.Paid => $"Keep {others} as it is. If the programme paid for {cancelled} without a reason, the money goes back: PHP {kept}. Ask the programme office how, and post each return with its day. If a payment was only entered twice, void the extra entry.",
                Rest.AskedAgain => $"Look at why {cancelled} was cancelled. If {others} only replaces it, mark its lines paid with the same amount and day. If not, take them off the billing. The programme must not be asked twice.",
                _ => $"Look at the bank record and at why {cancelled} was cancelled. If the learners had a right to the money, bill them again and mark the new lines paid. If not, the money goes back: PHP {kept}. Post each return with its day.",
            });
    }
}
