namespace PhSchool.Rules.Ledger;

/// <summary>
/// What a family owes for one school year, split by how long each amount has been overdue. The parts always
/// come to the balance: not due, the four ages and what has no due date yet, less the credit.
/// </summary>
/// <remarks>The ages are this system's own choice and no rule: 1 to 30, 31 to 60, 61 to 90 and more than 90 days.</remarks>
/// <param name="Charged">Charges that stand.</param>
/// <param name="Less">Discounts and subsidies.</param>
/// <param name="Paid">What the family paid, less what was refunded to it.</param>
/// <param name="Balance">The family's closing balance. Below zero is money the school holds for the family.</param>
/// <param name="NotDue">Due on the day asked about or later.</param>
/// <param name="Days1To30">Overdue for 1 to 30 days.</param>
/// <param name="Days31To60">Overdue for 31 to 60 days.</param>
/// <param name="Days61To90">Overdue for 61 to 90 days.</param>
/// <param name="Over90Days">Overdue for more than 90 days.</param>
/// <param name="DueDateNotDecided">Owed again because a subsidy was withdrawn, with no date set by the school.</param>
/// <param name="Credit">Paid and not used by any due.</param>
/// <param name="EarlierYears">The family's balance of earlier school years. It is not part of the balance.</param>
public sealed record AgedBalance(
    Centavos Charged,
    Centavos Less,
    Centavos Paid,
    Centavos Balance,
    Centavos NotDue,
    Centavos Days1To30,
    Centavos Days31To60,
    Centavos Days61To90,
    Centavos Over90Days,
    Centavos DueDateNotDecided,
    Centavos Credit,
    Centavos EarlierYears)
{
    public static AgedBalance Zero { get; } = new(
        Centavos.Zero, Centavos.Zero, Centavos.Zero, Centavos.Zero, Centavos.Zero, Centavos.Zero,
        Centavos.Zero, Centavos.Zero, Centavos.Zero, Centavos.Zero, Centavos.Zero, Centavos.Zero);

    public Centavos Overdue => Days1To30 + Days31To60 + Days61To90 + Over90Days;

    public static AgedBalance Of(StatementOfAccount statement)
    {
        Centavos Late(int from, int until) => statement.Dues
            .Where(due => statement.AsOf.DayNumber - due.Due.DueDate.DayNumber is var days && days >= from && days <= until)
            .Aggregate(Centavos.Zero, (sum, due) => sum + due.Remaining);

        StatementTotals totals = statement.Totals;
        return new AgedBalance(
            totals.Charges,
            totals.Discounts + totals.SubsidyCredits,
            totals.FamilyPayments - totals.FamilyRefunds,
            statement.Closing.Family,
            Late(int.MinValue, 0),
            Late(1, 30),
            Late(31, 60),
            Late(61, 90),
            Late(91, int.MaxValue),
            statement.DueDateNotDecided?.Remaining ?? Centavos.Zero,
            statement.FamilyCredit,
            statement.EarlierYears.Family);
    }

    public static AgedBalance operator +(AgedBalance a, AgedBalance b) => new(
        a.Charged + b.Charged,
        a.Less + b.Less,
        a.Paid + b.Paid,
        a.Balance + b.Balance,
        a.NotDue + b.NotDue,
        a.Days1To30 + b.Days1To30,
        a.Days31To60 + b.Days31To60,
        a.Days61To90 + b.Days61To90,
        a.Over90Days + b.Over90Days,
        a.DueDateNotDecided + b.DueDateNotDecided,
        a.Credit + b.Credit,
        a.EarlierYears + b.EarlierYears);
}
