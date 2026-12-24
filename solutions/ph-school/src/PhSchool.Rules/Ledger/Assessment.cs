using PhSchool.Rules.Model;

namespace PhSchool.Rules.Ledger;

public sealed record AssessedDiscount(string Code, string Name, Centavos Amount);

public sealed record AssessedLine(string Code, string Name, Centavos Amount, IReadOnlyList<AssessedDiscount> Discounts)
{
    public Centavos DiscountTotal => Discounts.Aggregate(Centavos.Zero, (sum, discount) => sum + discount.Amount);

    public Centavos Net => Amount - DiscountTotal;
}

/// <summary>The fees of one enrolment, line by line, before any subsidy or payment.</summary>
public sealed record Assessment(string LearnerId, SchoolYear SchoolYear, IReadOnlyList<AssessedLine> Lines)
{
    public Centavos Charges => Lines.Aggregate(Centavos.Zero, (sum, line) => sum + line.Amount);

    public Centavos Discounts => Lines.Aggregate(Centavos.Zero, (sum, line) => sum + line.DiscountTotal);

    public Centavos Net => Charges - Discounts;

    /// <summary>
    /// The entries to post: one charge for each line and one discount for each discount on a line. Ids and
    /// references start with <paramref name="reference"/>, so posting the same assessment twice is refused.
    /// </summary>
    public IReadOnlyList<LedgerEntry> ToEntries(string reference, DateOnly date)
    {
        var entries = new List<LedgerEntry>();
        foreach (AssessedLine line in Lines.Where(line => line.Amount > Centavos.Zero))
        {
            entries.Add(Entry($"{reference}/{line.Code}", LedgerEntryKind.Charge, line.Amount, line.Name));
            entries.AddRange(line.Discounts.Select(discount => Entry(
                $"{reference}/{line.Code}/{discount.Code}",
                LedgerEntryKind.Discount,
                discount.Amount,
                $"{discount.Name}: {line.Name}")));
        }

        return entries;

        LedgerEntry Entry(string id, LedgerEntryKind kind, Centavos amount, string description) =>
            new(id, LearnerId, SchoolYear, date, id, kind, amount, description);
    }
}

public static class Assessments
{
    /// <summary>Applies the discounts in the order given.</summary>
    public static LedgerResult<Assessment> Assess(
        Enrolment enrolment,
        FeeSchedule schedule,
        IReadOnlyList<DiscountRule> discounts,
        AssessmentPolicy policy)
    {
        List<LedgerProblem> problems = CheckSchedule(enrolment, schedule);
        problems.AddRange(CheckDiscounts(schedule, discounts));
        if (problems.Count > 0)
        {
            return new LedgerResult<Assessment>(null, problems);
        }

        var working = schedule.Lines.ToDictionary(line => line.Code, line => new WorkingLine(line), StringComparer.Ordinal);
        foreach (DiscountRule discount in discounts)
        {
            bool fits = discount.Percent is decimal percent
                ? TakePercentage(working, discount, percent, policy)
                : TakeFixed(working, discount, discount.FixedAmount!.Value);
            if (!fits)
            {
                problems.Add(Problem(LedgerCodes.DiscountTooLarge, $"The discount {discount.Code} is more than what is left on its fee lines."));
            }
        }

        if (problems.Count > 0)
        {
            return new LedgerResult<Assessment>(null, problems);
        }

        List<AssessedLine> lines = [.. schedule.Lines.Select(line => new AssessedLine(line.Code, line.Name, line.Amount, working[line.Code].Discounts))];
        return new LedgerResult<Assessment>(new Assessment(enrolment.LearnerId, enrolment.SchoolYear, lines), []);
    }

    private static bool TakePercentage(
        Dictionary<string, WorkingLine> working,
        DiscountRule discount,
        decimal percent,
        AssessmentPolicy policy)
    {
        bool fits = true;
        foreach (string code in discount.LineCodes)
        {
            WorkingLine line = working[code];
            fits &= policy.PercentageBase == PercentageBase.FullAmount
                ? line.TakeOfFullAmount(discount, percent, policy.Rounding)
                : line.Take(discount, Percentages.Of(line.Left, percent, policy.Rounding));
        }

        return fits;
    }

    private static bool TakeFixed(Dictionary<string, WorkingLine> working, DiscountRule discount, Centavos amount)
    {
        Centavos left = amount;
        foreach (string code in discount.LineCodes)
        {
            WorkingLine line = working[code];
            Centavos part = line.Left < left ? line.Left : left;
            line.Take(discount, part);
            left -= part;
        }

        return left == Centavos.Zero;
    }

    private static List<LedgerProblem> CheckSchedule(Enrolment enrolment, FeeSchedule schedule)
    {
        var problems = new List<LedgerProblem>();
        if (schedule.SchoolYear != enrolment.SchoolYear || schedule.GradeLevel != enrolment.GradeLevel)
        {
            problems.Add(Problem(LedgerCodes.FeeScheduleMismatch, "The fee schedule is for another grade level or school year."));
        }

        if (schedule.Lines.Any(line => string.IsNullOrWhiteSpace(line.Code) || line.Amount.IsNegative))
        {
            problems.Add(Problem(LedgerCodes.FeeLineInvalid, "Every fee line needs a code and an amount that is not negative."));
        }

        if (!LedgerLimits.CanAddUp(schedule.Lines.Select(line => line.Amount)))
        {
            problems.Add(Problem(LedgerCodes.AmountTooLarge, "The fees add up to more than the system can hold."));
        }

        if (HasDuplicates(schedule.Lines.Select(line => line.Code)))
        {
            problems.Add(Problem(LedgerCodes.FeeLineDuplicate, "Two fee lines have the same code."));
        }

        return problems;
    }

    private static IEnumerable<LedgerProblem> CheckDiscounts(FeeSchedule schedule, IReadOnlyList<DiscountRule> discounts)
    {
        if (HasDuplicates(discounts.Select(discount => discount.Code)))
        {
            yield return Problem(LedgerCodes.DiscountDuplicate, "The same discount is given twice.");
        }

        var known = schedule.Lines.Select(line => line.Code).ToHashSet(StringComparer.Ordinal);
        foreach (DiscountRule discount in discounts)
        {
            bool valueIsValid = discount.Percent is > 0m and <= 100m || discount.FixedAmount > Centavos.Zero;
            if (string.IsNullOrWhiteSpace(discount.Code) || !valueIsValid || discount.LineCodes.Count == 0 || HasDuplicates(discount.LineCodes))
            {
                yield return Problem(
                    LedgerCodes.DiscountInvalid,
                    "A discount needs a code, one or more different fee lines, and a percentage up to 100 or an amount above zero.");
            }

            if (discount.LineCodes.Any(code => !known.Contains(code)))
            {
                yield return Problem(LedgerCodes.DiscountLineUnknown, $"The discount {discount.Code} names a fee line that is not in the schedule.");
            }
        }
    }

    private static bool HasDuplicates(IEnumerable<string> codes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return codes.Any(code => !seen.Add(code));
    }

    private static LedgerProblem Problem(string code, string message) => new(code, true, message);

    private sealed class WorkingLine(FeeLine fee)
    {
        private decimal _exactLeft = fee.Amount.Value;

        public Centavos Left { get; private set; } = fee.Amount;

        public List<AssessedDiscount> Discounts { get; } = [];

        public bool TakeOfFullAmount(DiscountRule discount, decimal percent, CentavoRounding rounding)
        {
            decimal exactAfter = _exactLeft - Percentages.ExactOf(fee.Amount, percent);
            if (exactAfter < 0m)
            {
                return false;
            }

            Centavos rounded = Percentages.Of(fee.Amount, percent, rounding);
            bool takesTheRest = exactAfter == 0m || rounded > Left;
            bool taken = Take(discount, takesTheRest ? Left : rounded);
            _exactLeft = exactAfter;
            return taken;
        }

        public bool Take(DiscountRule discount, Centavos amount)
        {
            if (amount > Left)
            {
                return false;
            }

            if (amount > Centavos.Zero)
            {
                Left -= amount;
                _exactLeft -= amount.Value;
                Discounts.Add(new AssessedDiscount(discount.Code, discount.Name, amount));
            }

            return true;
        }
    }
}
