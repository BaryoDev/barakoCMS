namespace PhSchool.Rules.Vouchers;

/// <summary>
/// Two bills of one programme that bill the same part of the year for the same learners. That is one mistake with the
/// bill and not one for each learner, and most often it is only the instalment number.
/// </summary>
internal sealed class RepeatedBills
{
    private const int EnoughToBlameTheBill = 5;

    private readonly VoucherIndex _index;
    private readonly List<Repeat> _found = [];
    private readonly Dictionary<string, VoucherBillingLine?> _settled = new(StringComparer.Ordinal);

    public RepeatedBills(VoucherIndex index, IReadOnlyList<VoucherBillingLine> lines)
    {
        _index = index;
        Dictionary<string, DateOnly?> billedOn = (index.Records.Receivables ?? [])
            .GroupBy(b => b.BillingId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().BilledOn, StringComparer.Ordinal);
        foreach (IGrouping<string, VoucherBillingLine> programme in lines.GroupBy(l => l.ProgrammeId, StringComparer.Ordinal))
        {
            List<List<VoucherBillingLine>> bills =
            [
                .. programme
                    .GroupBy(l => l.BillingId, StringComparer.Ordinal)
                    .OrderBy(g => billedOn.GetValueOrDefault(g.Key) ?? DateOnly.MaxValue)
                    .ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.ToList()),
            ];
            for (int later = 1; later < bills.Count; later++)
            {
                Compare(bills.Take(later), bills[later], programme.ToLookup(l => l.LearnerId, StringComparer.Ordinal));
            }
        }

        Lines = [.. lines.Where(l => !_settled.TryGetValue(l.Id, out VoucherBillingLine? now) || now is not null).Select(l => _settled.GetValueOrDefault(l.Id) ?? l)];
    }

    /// <remarks>
    /// <para><c>Lines</c>: The lines of the later bill that repeat the earlier one.</para>
    /// <para><c>FitsTheGrants</c>: True when both lines together are no more than the grant, so one is probably another instalment.</para>
    /// <para><c>SetAside</c>: Lines the other checks leave out. The rest are read as the instalment that is missing.</para>
    /// </remarks>
    public sealed record Repeat(
        string EarlierBill, string LaterBill, IReadOnlyList<VoucherBillingLine> Lines, bool FitsTheGrants, IReadOnlyList<VoucherBillingLine> SetAside)
    {
        public int Learners { get; } = Lines.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
    }

    public IReadOnlyList<Repeat> Found => _found;

    /// <summary>The lines as the other checks should read them.</summary>
    public IReadOnlyList<VoucherBillingLine> Lines { get; }

    public static bool BillTheSamePart(VoucherBillingLine a, VoucherBillingLine b) =>
        a.Instalment is null || b.Instalment is null || a.Instalment == b.Instalment;

    private void Compare(IEnumerable<List<VoucherBillingLine>> earlier, List<VoucherBillingLine> later, ILookup<string, VoucherBillingLine> ofLearner)
    {
        int learners = later.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
        foreach (List<VoucherBillingLine> bill in earlier)
        {
            ILookup<string, VoucherBillingLine> there = bill.ToLookup(l => l.LearnerId, StringComparer.Ordinal);
            List<VoucherBillingLine> same = [.. later.Where(l => there[l.LearnerId].Any(other => BillTheSamePart(l, other)))];
            int shared = same.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
            if (shared >= EnoughToBlameTheBill || (shared > 1 && shared == learners))
            {
                Settle(bill[0].BillingId, same, ofLearner);
                return;
            }
        }
    }

    private void Settle(string earlierBill, List<VoucherBillingLine> same, ILookup<string, VoucherBillingLine> ofLearner)
    {
        List<bool> fits = [.. same.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Select(id => FitTheGrant(id, [.. ofLearner[id]])).OfType<bool>()];
        bool fitsTheGrants = fits.Count(f => f) * 2 >= fits.Count;
        HashSet<string> repeated = [.. same.Select(l => l.Id)];
        List<VoucherBillingLine> setAside = [];
        foreach (VoucherBillingLine line in same)
        {
            int? free = fitsTheGrants ? FreeInstalment(line, [.. ofLearner[line.LearnerId].Where(l => !repeated.Contains(l.Id)).Select(l => l.Instalment)]) : null;
            _settled[line.Id] = free is null ? null : line with { Instalment = free };
            if (free is null)
            {
                setAside.Add(line);
            }
        }

        _found.Add(new Repeat(earlierBill, same[0].BillingId, same, fitsTheGrants, setAside));
    }

    /// <summary>Null when there is no grant to compare with.</summary>
    private bool? FitTheGrant(string learner, List<VoucherBillingLine> lines)
    {
        List<VoucherGrant> grants = [.. _index.GrantsOf(learner, lines[0].ProgrammeId).Where(g => g.Status != GrantStatus.Pending)];
        return grants.Count == 0 ? null : lines.Sum(l => l.Amount.Value) <= grants.Max(g => g.Amount.Value);
    }

    private int? FreeInstalment(VoucherBillingLine line, List<int?> taken)
    {
        if (line.Instalment is null || taken.Contains(null))
        {
            return null;
        }

        PolicyValue<int>? rule = _index.Programmes.GetValueOrDefault(line.ProgrammeId)?.InstalmentsPerYear;
        int most = rule is { IsKnown: true } ? rule.Value : taken.Count + 1;
        return Enumerable.Range(1, most).Select(n => (int?)n).FirstOrDefault(n => !taken.Contains(n));
    }
}
