namespace PhSchool.Rules.Vouchers;

/// <summary>
/// Two bills of one programme that bill the same part of the year for the same learners. That is one mistake with the
/// bill and not one for each learner, and most often it is only the instalment number.
/// </summary>
internal sealed class RepeatedBills
{
    public const int EnoughToBlameTheBill = 5;

    private readonly VoucherIndex _index;
    private readonly List<Repeat> _found = [];
    private readonly Dictionary<string, VoucherBillingLine?> _settled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateOnly?> _billedOn;
    private readonly ILookup<(string Learner, string Programme), VoucherBillingLine> _typed;

    public RepeatedBills(VoucherIndex index, IReadOnlyList<VoucherBillingLine> lines)
    {
        _index = index;
        _typed = lines.ToLookup(l => (l.LearnerId, l.ProgrammeId));
        _billedOn = (index.Records.Receivables ?? [])
            .GroupBy(b => b.BillingId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().BilledOn, StringComparer.Ordinal);
        foreach (IGrouping<string, VoucherBillingLine> programme in lines.GroupBy(l => l.ProgrammeId, StringComparer.Ordinal))
        {
            List<List<VoucherBillingLine>> bills =
            [
                .. programme
                    .GroupBy(l => l.BillingId, StringComparer.Ordinal)
                    .OrderBy(g => _billedOn.GetValueOrDefault(g.Key) ?? DateOnly.MaxValue)
                    .ThenBy(g => g.Min(l => l.ReceivedOn) ?? DateOnly.MaxValue)
                    .ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.ToList()),
            ];
            ILookup<string, VoucherBillingLine> ofLearner = programme.ToLookup(l => l.LearnerId, StringComparer.Ordinal);
            ILookup<string, int> billsOf = bills.SelectMany((bill, i) => bill.Select(l => (l.LearnerId, i))).Distinct().ToLookup(x => x.LearnerId, x => x.i, StringComparer.Ordinal);
            for (int later = 1; later < bills.Count; later++)
            {
                IEnumerable<int> earlier = bills[later].Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).SelectMany(id => billsOf[id]).Where(i => i < later).Distinct().Order();
                Compare(earlier.Select(i => bills[i]), bills[later], ofLearner);
            }
        }

        Lines = [.. lines.Where(l => !_settled.TryGetValue(l.Id, out VoucherBillingLine? now) || now is not null).Select(l => _settled.GetValueOrDefault(l.Id) ?? l)];
    }

    /// <remarks>
    /// <para><c>Lines</c>: The lines of the later bill that repeat the earlier one.</para>
    /// <para><c>FitsTheGrants</c>: True when both lines together are no more than the grant, so one is probably another instalment.</para>
    /// <para><c>SetAside</c>: Lines the other checks leave out. The rest are read as the instalment that is missing.</para>
    /// <para><c>TooEarly</c>: The cut-off of the missing instalment, when the later bill came before it or it is still to
    /// come. The later bill can then hardly be for that instalment.</para>
    /// </remarks>
    public sealed record Repeat(
        string EarlierBill, string LaterBill, IReadOnlyList<VoucherBillingLine> Lines, bool FitsTheGrants, IReadOnlyList<VoucherBillingLine> SetAside, DateOnly? TooEarly)
    {
        public int Learners { get; } = Lines.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
    }

    public IReadOnlyList<Repeat> Found => _found;

    /// <summary>The lines as the other checks should read them.</summary>
    public IReadOnlyList<VoucherBillingLine> Lines { get; }

    public static bool BillTheSamePart(VoucherBillingLine a, VoucherBillingLine b) =>
        a.Instalment is null || b.Instalment is null || a.Instalment == b.Instalment;

    /// <summary>Both ask for one part of the year, and one is not simply the rest of the grant or what a raise added.</summary>
    public bool AskForTheSame(VoucherBillingLine a, VoucherBillingLine b) => BillTheSamePart(a, b) && !AreParts(a, b);

    /// <summary>
    /// Two different amounts for one part of the year that are together no more than the grant. Equal amounts count only
    /// where no line has an instalment number and all of them come to the grant exactly, because one alone would be too little.
    /// </summary>
    public bool AreParts(VoucherBillingLine a, VoucherBillingLine b)
    {
        List<VoucherBillingLine> all = [.. _typed[(a.LearnerId, a.ProgrammeId)]];
        return BillTheSamePart(a, b)
            && FitTheGrant(a.LearnerId, all) == true
            && (a.Amount != b.Amount || (all.TrueForAll(l => l.Instalment is null) && GrantAmounts(a.LearnerId, a.ProgrammeId).Contains(all.Sum(l => l.Amount.Value))));
    }

    private IEnumerable<long> GrantAmounts(string learner, string programme) =>
        _index.GrantsOf(learner, programme).Where(g => g.Status != GrantStatus.Pending).Select(g => g.Amount.Value);

    /// <summary>The cut-off of the instalment this line would be for if its number is wrong, when the line is too early for it.</summary>
    public DateOnly? TooEarlyForAnother(VoucherBillingLine line)
    {
        int? free = FreeInstalment(line, [.. _typed[(line.LearnerId, line.ProgrammeId)].Where(l => l.Id != line.Id).Select(l => l.Instalment)]);
        return free is null ? null : TooEarly(line, free);
    }

    private void Compare(IEnumerable<List<VoucherBillingLine>> earlier, List<VoucherBillingLine> later, ILookup<string, VoucherBillingLine> ofLearner)
    {
        int learners = later.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
        foreach (List<VoucherBillingLine> bill in earlier)
        {
            ILookup<string, VoucherBillingLine> there = bill.ToLookup(l => l.LearnerId, StringComparer.Ordinal);
            List<VoucherBillingLine> same = [.. later.Where(l => there[l.LearnerId].Any(other => AskForTheSame(l, other)))];
            int shared = same.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count();
            if (shared >= EnoughToBlameTheBill || (shared > 1 && shared == learners))
            {
                Settle(bill[0].BillingId, same, later, ofLearner);
                return;
            }
        }
    }

    private void Settle(string earlierBill, List<VoucherBillingLine> same, List<VoucherBillingLine> bill, ILookup<string, VoucherBillingLine> ofLearner)
    {
        List<bool> fits = [.. same.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Select(id => FitTheGrant(id, [.. ofLearner[id]])).OfType<bool>()];
        bool fitsTheGrants = fits.Count(f => f) * 2 >= fits.Count;
        HashSet<string> repeated = [.. same.Select(l => l.Id)];
        Dictionary<string, int?> freeOf = same.ToDictionary(l => l.Id, l => fitsTheGrants ? FreeInstalment(l, [.. ofLearner[l.LearnerId].Where(x => !repeated.Contains(x.Id)).Select(x => x.Instalment)]) : null);
        DateOnly? tooEarly = same.Where(l => freeOf[l.Id] is not null).Max(l => TooEarly(l, freeOf[l.Id]));
        List<VoucherBillingLine> setAside = [];
        foreach (VoucherBillingLine line in same)
        {
            int? free = tooEarly is null ? freeOf[line.Id] : null;
            _settled[line.Id] = free is null ? null : line with { Instalment = free };
            if (free is null)
            {
                setAside.Add(line);
            }
        }

        // The number stands on the bill, so it is as wrong for a learner whose first line is gone.
        if (_settled.GetValueOrDefault(same[0].Id)?.Instalment is { } right)
        {
            foreach (VoucherBillingLine line in bill.Where(l => !repeated.Contains(l.Id) && l.Instalment == same[0].Instalment))
            {
                _settled[line.Id] = line with { Instalment = right };
            }
        }

        _found.Add(new Repeat(earlierBill, same[0].BillingId, same, fitsTheGrants, setAside, tooEarly));
    }

    private DateOnly? TooEarly(VoucherBillingLine line, int? instalment) =>
        _index.CutOffFor(line with { Instalment = instalment }) is { } cutOff && (_index.Records.AsOf < cutOff || _billedOn.GetValueOrDefault(line.BillingId) < cutOff) ? cutOff : null;

    /// <summary>Null when there is no grant to compare with.</summary>
    private bool? FitTheGrant(string learner, List<VoucherBillingLine> lines)
    {
        List<long> grants = [.. GrantAmounts(learner, lines[0].ProgrammeId)];
        return grants.Count == 0 ? null : lines.Sum(l => l.Amount.Value) <= grants.Max();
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
