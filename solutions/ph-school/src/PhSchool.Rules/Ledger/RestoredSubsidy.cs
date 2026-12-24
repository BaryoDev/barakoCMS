namespace PhSchool.Rules.Ledger;

/// <summary>
/// When an amount falls due that the family owes again because a subsidy was withdrawn. The school decides
/// this and there is no default. It never falls due before the day of the withdrawal.
/// </summary>
public sealed record RestoredSubsidyPolicy
{
    private RestoredSubsidyPolicy(int? daysAfterWithdrawal, DateOnly? fixedDate)
    {
        DaysAfterWithdrawal = daysAfterWithdrawal;
        FixedDate = fixedDate;
    }

    public int? DaysAfterWithdrawal { get; }

    public DateOnly? FixedDate { get; }

    public static RestoredSubsidyPolicy DaysAfter(int days) => days is >= 0 and <= 366
        ? new RestoredSubsidyPolicy(days, null)
        : throw new ArgumentOutOfRangeException(nameof(days), "Choose from 0 to 366 days.");

    public static RestoredSubsidyPolicy OnDate(DateOnly date) => new(null, date);

    public DateOnly DueDateFor(DateOnly withdrawnOn) =>
        DaysAfterWithdrawal is int days ? withdrawnOn.AddDays(days)
        : FixedDate > withdrawnOn ? FixedDate.Value
        : withdrawnOn;
}

/// <summary>What is still to pay of an amount that has no due date yet.</summary>
public sealed record UndecidedDue(Centavos Remaining)
{
    public const string Message = "Due date not decided. A subsidy was withdrawn, and the school has not set when the amount falls due.";
}

internal static class RestoredSubsidies
{
    /// <summary>Stands for no date inside the allocation only, so money pays every dated due first.</summary>
    public static readonly DateOnly NotDecided = DateOnly.MaxValue;

    /// <summary>
    /// One due for each day the subsidy total went down. A later credit makes up for it, so a credit voided
    /// and posted again with the right amount restores only the difference. It is never more than
    /// <paramref name="mostOwed"/>, the family's net charges and refunds, because a charge can be cancelled
    /// together with its subsidy.
    /// </summary>
    public static List<DueItem> Dues(IEnumerable<StatementLine> lines, Centavos mostOwed, RestoredSubsidyPolicy? policy)
    {
        var open = new List<(DateOnly Date, Centavos Amount)>();
        foreach (IGrouping<DateOnly, StatementLine> day in lines.GroupBy(line => line.Entry.Date))
        {
            Centavos change = day.Aggregate(Centavos.Zero, (sum, line) => sum + SubsidyCredited(line));
            if (change.IsNegative)
            {
                open.Add((day.Key, -change));
            }
            else
            {
                Reduce(open, change);
            }
        }

        Centavos total = open.Aggregate(Centavos.Zero, (sum, item) => sum + item.Amount);
        Centavos most = mostOwed.IsNegative ? Centavos.Zero : mostOwed;
        if (total > most)
        {
            Reduce(open, total - most);
        }

        return [.. open.Select(item => new DueItem(
            $"restored-{item.Date:yyyy-MM-dd}",
            "Subsidy withdrawn",
            policy?.DueDateFor(item.Date) ?? NotDecided,
            item.Amount))];
    }

    /// <summary>Only a credit or its void moves both balances, in opposite directions.</summary>
    private static Centavos SubsidyCredited(StatementLine line) =>
        line.Effect.Family == -line.Effect.Subsidy ? line.Effect.Subsidy : Centavos.Zero;

    private static void Reduce(List<(DateOnly Date, Centavos Amount)> open, Centavos by)
    {
        while (by > Centavos.Zero && open.Count > 0)
        {
            (DateOnly date, Centavos amount) = open[0];
            if (amount > by)
            {
                open[0] = (date, amount - by);
                return;
            }

            open.RemoveAt(0);
            by -= amount;
        }
    }
}
