using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>
/// What the reported findings would change on the bill. A summary made before or after such a mistake differs
/// from the lines by exactly these changes, and that is not a second mistake.
/// </summary>
internal sealed class BillingCorrections
{
    private const int MostStates = 4096;

    private readonly HashSet<string> _dropped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GradeLevel> _grades = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Centavos> _amounts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _asOthers = new(StringComparer.Ordinal);
    private readonly List<VoucherBillingLine> _alsoOnBill = [];
    private readonly List<(string Programme, GradeLevel Grade, Centavos Amount)> _missing = [];

    public void Drop(IEnumerable<VoucherBillingLine> lines) => _dropped.UnionWith(lines.Select(l => l.Id));

    public void Move(VoucherBillingLine line, GradeLevel grade) => _grades[line.Id] = grade;

    public void Pay(VoucherBillingLine line, Centavos amount) => _amounts[line.Id] = amount;

    /// <summary>The right amount is not known, but it is probably one the bill has on other lines.</summary>
    public void PayAsOthers(VoucherBillingLine line) => _asOthers.Add(line.Id);

    /// <summary>Lines printed on a bill of this year that are not this year's.</summary>
    public void AlsoOnBill(IEnumerable<VoucherBillingLine> lines) => _alsoOnBill.AddRange(lines);

    public void AddMissing(string programmeId, GradeLevel grade, Centavos amount) => _missing.Add((programmeId, grade, amount));

    /// <summary>True when the lines of this grade, with some of the reported corrections made, give this count and total.</summary>
    public bool CanGive(string billingId, string programmeId, IReadOnlyList<VoucherBillingLine> bill, GradeLevel grade, int learners, long total, bool isOnlyBill)
    {
        List<VoucherBillingLine> lines = [.. bill.Where(l => l.GradeLevel == grade)];
        long billed = lines.Sum(l => l.Amount.Value);
        HashSet<(int Learners, long Total)> reachable =
        [
            (lines.Count, billed),
            (lines.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count(), billed),
        ];
        IEnumerable<(int, long)> alsoOnBill = _alsoOnBill
            .Where(l => l.BillingId == billingId && l.ProgrammeId == programmeId && l.GradeLevel == grade)
            .Select(l => (1, l.Amount.Value));
        foreach ((int count, long amount) in Changes(bill, grade).Concat(alsoOnBill).TakeWhile(_ => reachable.Count < MostStates))
        {
            reachable.UnionWith([.. reachable.Select(r => (r.Learners + count, r.Total + amount))]);
        }

        foreach ((_, _, Centavos grant) in _missing.Where(m => m.Programme == programmeId && m.Grade == grade).TakeWhile(_ => reachable.Count < MostStates))
        {
            // With several bills in a year each holds a part of a grant, and the other lines show how large a part.
            List<long> parts = isOnlyBill ? [grant.Value] : [.. bill.Select(l => l.Amount.Value).Distinct()];
            reachable.UnionWith([.. reachable.SelectMany(r => parts.Select(p => (r.Learners + 1, r.Total + p)))]);
        }

        return reachable.Contains((learners, total));
    }

    private IEnumerable<(int Learners, long Total)> Changes(IReadOnlyList<VoucherBillingLine> bill, GradeLevel grade)
    {
        List<long> usual = _asOthers.Count == 0 ? [] : [.. bill.Where(l => !_asOthers.Contains(l.Id)).Select(l => l.Amount.Value).Distinct()];
        foreach (VoucherBillingLine line in bill)
        {
            bool isHere = line.GradeLevel == grade;
            bool moves = _grades.TryGetValue(line.Id, out GradeLevel target);
            if (isHere && (moves || _dropped.Contains(line.Id)))
            {
                yield return (-1, -line.Amount.Value);
            }

            if (moves && target == grade)
            {
                yield return (1, line.Amount.Value);
            }

            if (isHere && _amounts.TryGetValue(line.Id, out Centavos amount))
            {
                yield return (0, amount.Value - line.Amount.Value);
            }

            foreach (long other in isHere && _asOthers.Contains(line.Id) ? usual : [])
            {
                yield return (0, other - line.Amount.Value);
            }
        }
    }
}
