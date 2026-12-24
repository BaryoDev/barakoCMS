using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>
/// Which school year each bill is for, told by most of its lines. A line dated another year on a bill of this
/// year still asks for this year's money, so it must not slip past the checks.
/// </summary>
internal sealed class BillYears
{
    private readonly SchoolYear _year;
    private readonly HashSet<string> _adoptedIds;
    private readonly Dictionary<string, SchoolYear> _billYear;

    public BillYears(VoucherRecords records, IReadOnlyList<VoucherBillingLine> liveLines)
    {
        _year = records.SchoolYear;
        _billYear = liveLines
            .GroupBy(l => l.BillingId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, MostLines, StringComparer.Ordinal);
        Misdated = [.. liveLines.Where(IsMisdated)];

        HashSet<(string, string)> billedThisYear = [.. liveLines.Where(l => l.SchoolYear == _year).Select(l => (l.LearnerId, l.ProgrammeId))];
        HashSet<(string Learner, SchoolYear Year)> enrolled = [.. records.Enrolments.Where(e => VoucherIndex.TookEffect(e.Status)).Select(e => (e.LearnerId, e.SchoolYear))];
        HashSet<SchoolYear> yearsOnRecord = [.. enrolled.Select(e => e.Year)];
        Adopted =
        [
            .. Misdated
                .Where(l => l.SchoolYear != _year && !billedThisYear.Contains((l.LearnerId, l.ProgrammeId)))
                .Where(l => !IsClaimForAnEarlierYear(l, enrolled, yearsOnRecord)),
        ];
        _adoptedIds = [.. Adopted.Select(l => l.Id)];
    }

    /// <summary>Lines whose school year does not fit their bill, or is still to come.</summary>
    public IReadOnlyList<VoucherBillingLine> Misdated { get; }

    /// <summary>The misdated lines that can only be meant for this year. They are checked as this year's.</summary>
    public IReadOnlyList<VoucherBillingLine> Adopted { get; }

    public bool IsAdopted(string lineId) => _adoptedIds.Contains(lineId);

    public bool IsForAnotherYear(string billingId) => _billYear.TryGetValue(billingId, out SchoolYear year) && year != _year;

    private bool IsMisdated(VoucherBillingLine line) =>
        line.SchoolYear.StartYear > _year.StartYear
        || (line.SchoolYear != _billYear[line.BillingId] && (line.SchoolYear == _year || _billYear[line.BillingId] == _year));

    // When the earlier year's enrolments were not supplied, nobody can say the learner was not there then.
    private bool IsClaimForAnEarlierYear(VoucherBillingLine line, HashSet<(string, SchoolYear)> enrolled, HashSet<SchoolYear> yearsOnRecord) =>
        line.SchoolYear.StartYear < _year.StartYear
        && !enrolled.Contains((line.LearnerId, _year))
        && (enrolled.Contains((line.LearnerId, line.SchoolYear)) || !yearsOnRecord.Contains(line.SchoolYear));

    private SchoolYear MostLines(IEnumerable<VoucherBillingLine> lines) =>
        lines
            .GroupBy(l => l.SchoolYear)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key == _year ? 0 : 1)
            .ThenByDescending(g => g.Key.StartYear)
            .First().Key;
}
