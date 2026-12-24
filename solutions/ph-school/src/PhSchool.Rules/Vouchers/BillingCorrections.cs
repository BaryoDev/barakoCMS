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
    private readonly List<(string Programme, GradeLevel Grade, Centavos Amount)> _missing = [];

    public void Drop(IEnumerable<VoucherBillingLine> lines) => _dropped.UnionWith(lines.Select(l => l.Id));

    public void Move(VoucherBillingLine line, GradeLevel grade) => _grades[line.Id] = grade;

    public void Pay(VoucherBillingLine line, Centavos amount) => _amounts[line.Id] = amount;

    public void AddMissing(string programmeId, GradeLevel grade, Centavos amount) => _missing.Add((programmeId, grade, amount));

    /// <summary>True when the lines of this grade, with some of the reported corrections made, give this count and total.</summary>
    public bool CanGive(string programmeId, IReadOnlyList<VoucherBillingLine> bill, GradeLevel grade, int learners, long total, bool isOnlyBill)
    {
        List<VoucherBillingLine> lines = [.. bill.Where(l => l.GradeLevel == grade)];
        long billed = lines.Sum(l => l.Amount.Value);
        HashSet<(int Learners, long Total)> reachable =
        [
            (lines.Count, billed),
            (lines.Select(l => l.LearnerId).Distinct(StringComparer.Ordinal).Count(), billed),
        ];
        foreach ((int count, long amount) in Changes(bill, grade).TakeWhile(_ => reachable.Count < MostStates))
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

    private IEnumerable<(int Learners, long Total)> Changes(IEnumerable<VoucherBillingLine> bill, GradeLevel grade)
    {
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
        }
    }
}
