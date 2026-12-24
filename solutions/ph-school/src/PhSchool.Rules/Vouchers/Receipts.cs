namespace PhSchool.Rules.Vouchers;

/// <summary>
/// What a programme paid for a learner, as the billing lines and the learner's account tell it. A school may write
/// it down in one of the two places or in both.
/// </summary>
internal sealed class Receipts
{
    private readonly ILookup<(string Learner, string Programme), SubsidyPayment> _onAccount;
    private readonly ILookup<(string Learner, string Programme), VoucherBillingLine> _cancelled;
    private readonly HashSet<string> _programmesOnAccounts;
    private readonly HashSet<(string Learner, string Programme)> _said = [];

    public Receipts(VoucherIndex index)
    {
        _onAccount = (index.Records.SubsidyPayments ?? [])
            .Where(p => p.SchoolYear == index.Year)
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .ToLookup(p => (p.LearnerId, p.ProgrammeId));
        _programmesOnAccounts = [.. _onAccount.Select(p => p.Key.Programme)];
        _cancelled = index.Records.BillingLines
            .Where(l => l.Status == BillingLineStatus.Cancelled && l.SchoolYear == index.Year && l.ReceivedAmount > Centavos.Zero)
            .OrderBy(l => l.Id, StringComparer.Ordinal)
            .ToLookup(l => (l.LearnerId, l.ProgrammeId));
        People = [.. _onAccount.Select(p => p.Key).Concat(_cancelled.Select(p => p.Key)).Distinct().OrderBy(p => p.Learner, StringComparer.Ordinal).ThenBy(p => p.Programme, StringComparer.Ordinal)];
    }

    /// <summary>Everybody with money from a programme on the account or on a cancelled line.</summary>
    public IReadOnlyList<(string Learner, string Programme)> People { get; }

    /// <summary>False when no account shows a payment of this programme, so the school does not post them there.</summary>
    public bool AreOnAccounts(string programme) => _programmesOnAccounts.Contains(programme);

    public IReadOnlyList<SubsidyPayment> OnAccount(string learner, string programme) => [.. _onAccount[(learner, programme)]];

    /// <summary>Cancelled lines that say money was received for them.</summary>
    public IReadOnlyList<VoucherBillingLine> OnCancelledLines(string learner, string programme) => [.. _cancelled[(learner, programme)]];

    /// <summary>True when a finding already says that the money of this learner goes back.</summary>
    public bool IsSaid(string learner, string programme) => _said.Contains((learner, programme));

    /// <summary>The end of a sentence that takes these lines off the bill, empty when nothing was received for them.</summary>
    public string GoesBack(LearnerCase learner, IReadOnlyList<VoucherBillingLine> lines)
    {
        long received = 0;
        foreach (IGrouping<string, VoucherBillingLine> programme in lines.GroupBy(l => l.ProgrammeId, StringComparer.Ordinal))
        {
            long onLines = programme.Sum(l => l.ReceivedAmount?.Value ?? 0);
            IReadOnlyList<SubsidyPayment> account = OnAccount(learner.LearnerId, programme.Key);
            bool isAll = programme.Count() == learner.LinesOf(programme.Key).Count;
            long back = isAll && account.Count > 0 ? account.Sum(p => p.Amount.Value) : onLines;
            if (back > 0)
            {
                received += back;
                _said.Add((learner.LearnerId, programme.Key));
            }
        }

        if (received > 0)
        {
            return $", and the money goes back: PHP {new Centavos(received)} was already received";
        }

        return lines.Any(l => l.Status == BillingLineStatus.Paid && l.ReceivedAmount is null)
            ? ", and the money goes back, because the line is marked paid"
            : string.Empty;
    }
}
