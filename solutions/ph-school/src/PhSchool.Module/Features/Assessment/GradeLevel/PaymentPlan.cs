using PhSchool.Rules;
using PhSchool.Rules.Ledger;

namespace PhSchool.Module.Features.Assessment.GradeLevel;

/// <summary>How the school splits a year's fees over due dates.</summary>
internal sealed record PaymentPlan(IReadOnlyList<DateOnly> DueDates, RemainderPlacement Remainder, DownPayment? Down)
{
    /// <summary>
    /// The instalments of one family. A family that owes less than the down payment, as one with a grant
    /// can, owes only that. A date with nothing to pay is left out.
    /// </summary>
    public IReadOnlyList<Instalment> For(Centavos total)
    {
        var down = Down is null || Down.Amount <= total ? Down : Down with { Amount = total };
        return [.. InstalmentPlan.Split(total, DueDates, Remainder, down).Instalments.Where(i => i.Amount > Centavos.Zero)];
    }

    /// <summary>Why the plan cannot be used, or null.</summary>
    public string? Problem()
    {
        try
        {
            For(Down?.Amount ?? Centavos.Zero);
            return null;
        }
        catch (ArgumentException)
        {
            return "The payment plan needs at least one due date, and its dates have to be in order after the down payment.";
        }
    }
}
