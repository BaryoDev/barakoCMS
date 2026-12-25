namespace PhSchool.Rules.Vouchers;

/// <summary>
/// What a programme paid for a learner, as the billing lines and the learner's account tell it. A school may write
/// it down in one of the two places or in both.
/// </summary>
internal sealed class Receipts
{
    private readonly ILookup<(string Learner, string Programme), SubsidyPayment> _onAccount;
    private readonly ILookup<(string Learner, string Programme), VoucherBillingLine> _cancelled;
    private readonly ILookup<(string Learner, string Programme), VoucherBillingLine> _cancelledWithout;
    private readonly ILookup<(string Learner, string Programme), VoucherBillingLine> _live;
    private readonly ILookup<(string Learner, string Programme), VoucherBillingLine> _asRead;
    private readonly HashSet<string> _programmesOnAccounts;
    private readonly HashSet<(string Learner, string Programme)> _reported = [];

    public Receipts(VoucherIndex index)
    {
        _onAccount = (index.Records.SubsidyPayments ?? [])
            .Where(p => p.SchoolYear == index.Year)
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .ToLookup(p => (p.LearnerId, p.ProgrammeId));
        _programmesOnAccounts = [.. _onAccount.Where(p => p.Any(x => x.Amount > Centavos.Zero)).Select(p => p.Key.Programme)];
        List<VoucherBillingLine> cancelled =
        [
            .. index.Records.BillingLines
                .Where(l => l.Status == BillingLineStatus.Cancelled && l.SchoolYear == index.Year)
                .OrderBy(l => l.Id, StringComparer.Ordinal),
        ];
        _cancelled = cancelled.Where(l => l.ReceivedAmount > Centavos.Zero).ToLookup(l => (l.LearnerId, l.ProgrammeId));
        _cancelledWithout = cancelled.Where(l => !(l.ReceivedAmount > Centavos.Zero)).ToLookup(l => (l.LearnerId, l.ProgrammeId));
        _asRead = index.LiveLines.ToLookup(l => (l.LearnerId, l.ProgrammeId));
        _live = index.AllLiveLines.ToLookup(l => (l.LearnerId, l.ProgrammeId));
        People = [.. _onAccount.Select(p => p.Key).Concat(_cancelled.Select(p => p.Key)).Distinct().OrderBy(p => p.Learner, StringComparer.Ordinal).ThenBy(p => p.Programme, StringComparer.Ordinal)];
    }

    /// <summary>Everybody with money from a programme on the account or on a cancelled line.</summary>
    public IReadOnlyList<(string Learner, string Programme)> People { get; }

    /// <summary>False when no account shows a payment of this programme, so the school does not post them there.</summary>
    public bool AreOnAccounts(string programme) => _programmesOnAccounts.Contains(programme);

    public IReadOnlyList<SubsidyPayment> OnAccount(string learner, string programme) => [.. _onAccount[(learner, programme)]];

    /// <summary>Cancelled lines that say money was received for them.</summary>
    public IReadOnlyList<VoucherBillingLine> OnCancelledLines(string learner, string programme) => [.. _cancelled[(learner, programme)]];

    /// <summary>The same without lines that only gave their money to a new one: same part of the year, amount and day.</summary>
    public IReadOnlyList<VoucherBillingLine> CancelledAndNotReplaced(string learner, string programme) =>
        [.. _cancelled[(learner, programme)].Where(c => !_asRead[(learner, programme)].Any(l => l.Instalment == c.Instalment && l.ReceivedAmount == c.ReceivedAmount && l.ReceivedOn == c.ReceivedOn))];

    /// <summary>A school that writes what came in on the lines still has to post on the account what went back.</summary>
    public bool HasOnlyReturns(string learner, string programme) =>
        _onAccount[(learner, programme)].ToList() is { Count: > 0 } account && account.TrueForAll(p => p.Amount <= Centavos.Zero);

    /// <summary>Cancelled lines that say nothing was received, for a part of the year that no other line bills.</summary>
    public IReadOnlyList<VoucherBillingLine> OnCancelledLinesWithoutAmount(string learner, string programme) =>
        [.. _cancelledWithout[(learner, programme)].Where(c => !_asRead[(learner, programme)].Any(l => RepeatedBills.BillTheSamePart(c, l)))];

    /// <summary>What came in and what went back, from the account, or from the lines when the account shows only the return.</summary>
    public (Centavos Came, Centavos WentBack) InAndOut(string learner, string programme)
    {
        long came = 0;
        long back = 0;
        ILookup<string?, SubsidyPayment> voids = OnAccount(learner, programme).ToLookup(p => p.TakesBackId);
        foreach (SubsidyPayment payment in OnAccount(learner, programme).Where(p => p.TakesBackId is null))
        {
            long amount = payment.Amount.Value + voids[payment.Id].Sum(v => v.Amount.Value);
            came += Math.Max(amount, 0);
            back -= Math.Min(amount, 0);
        }

        long onLines = _live[(learner, programme)].Concat(CancelledAndNotReplaced(learner, programme)).Sum(l => l.ReceivedAmount?.Value ?? 0);
        return (new Centavos(came > 0 ? came : onLines), new Centavos(back));
    }

    /// <summary>What was received and not returned, from the account when it shows anything, or else from the lines.</summary>
    public Centavos Kept(string learner, string programme, IEnumerable<VoucherBillingLine>? lines = null)
    {
        IReadOnlyList<SubsidyPayment> account = OnAccount(learner, programme);
        if (HasOnlyReturns(learner, programme))
        {
            (Centavos came, Centavos back) = InAndOut(learner, programme);
            return came - back;
        }

        return new Centavos(account.Count > 0
            ? account.Sum(p => p.Amount.Value)
            : (lines ?? OnCancelledLines(learner, programme)).Sum(l => l.ReceivedAmount?.Value ?? 0));
    }

    /// <summary>True when a finding already speaks of the money of this learner.</summary>
    public bool IsReported(string learner, string programme) => _reported.Contains((learner, programme));

    public void Report(IEnumerable<(string Learner, string Programme)> people) => _reported.UnionWith(people);

    /// <summary>A sentence on the money for two bills of the same learners, empty when none is written down.</summary>
    public string OnTwoBills(string earlier, string later, IReadOnlyList<VoucherBillingLine> ofLater)
    {
        HashSet<(string, string)> people = [.. ofLater.Select(l => (l.LearnerId, l.ProgrammeId))];
        Centavos On(string bill) => new(people.Sum(p => _live[p].Where(l => l.BillingId == bill).Sum(l => l.ReceivedAmount?.Value ?? 0)));
        if (On(later) > Centavos.Zero)
        {
            return $" The programme paid PHP {On(earlier)} on bill {earlier} and PHP {On(later)} on bill {later}.";
        }

        Centavos onAccounts = new(people.Sum(p => _onAccount[p].Sum(x => x.Amount.Value)));
        return onAccounts > Centavos.Zero ? $" The accounts of these learners show PHP {onAccounts} from the programme." : string.Empty;
    }

    /// <summary>What the programme paid more than once when several lines bill one part of the year.</summary>
    public Centavos PaidAgain(LearnerCase learner, string programme, IReadOnlyList<VoucherBillingLine> repeated)
    {
        long again = repeated
            .GroupBy(l => l.Instalment)
            .Sum(g => g.Sum(l => l.ReceivedAmount?.Value ?? 0) - g.Max(l => l.ReceivedAmount?.Value ?? 0));
        IReadOnlyList<VoucherBillingLine> all = learner.LinesOf(programme);
        long once = all.Sum(l => l.ReceivedAmount?.Value ?? 0) - again;
        return new Centavos(Math.Clamp(Kept(learner.LearnerId, programme, all).Value - once, 0, again));
    }

    /// <summary>The end of a sentence that takes these lines off the bill, empty when nothing was received for them.</summary>
    public string GoesBack(LearnerCase learner, IReadOnlyList<VoucherBillingLine> lines)
    {
        long received = 0;
        foreach (IGrouping<string, VoucherBillingLine> programme in lines.GroupBy(l => l.ProgrammeId, StringComparer.Ordinal))
        {
            List<VoucherBillingLine> own = [.. programme];
            bool isAll = own.Count == learner.LinesOf(programme.Key).Count;
            long back = isAll ? Kept(learner.LearnerId, programme.Key, own).Value : own.Sum(l => l.ReceivedAmount?.Value ?? 0);
            received += Math.Max(back, 0);
            if (isAll || back > 0)
            {
                _reported.Add((learner.LearnerId, programme.Key));
            }
        }

        if (received > 0)
        {
            return $", and ask the programme office how the money goes back: PHP {new Centavos(received)} was already received";
        }

        return lines.Any(l => l.Status == BillingLineStatus.Paid && l.ReceivedAmount is null)
            ? ", and ask the programme office how the money goes back, because the line is marked paid"
            : string.Empty;
    }
}
