namespace PhSchool.Rules.Ledger;

public sealed record DueItem(string Id, string Label, DateOnly DueDate, Centavos Amount);

public sealed record CreditItem(string Id, Centavos Amount);

public sealed record AllocationPart(string CreditId, string DueId, Centavos Amount);

public sealed record DueStatus(DueItem Due, Centavos Paid)
{
    public Centavos Remaining => Due.Amount - Paid;
}

/// <summary>Where each credit went. <see cref="Left"/> is the overpayment, kept as credit.</summary>
public sealed record Allocation(
    IReadOnlyList<AllocationPart> Parts,
    IReadOnlyList<DueStatus> Dues,
    IReadOnlyList<CreditItem> Left)
{
    public Centavos CreditLeft => Left.Aggregate(Centavos.Zero, (sum, credit) => sum + credit.Amount);
}

public static class Allocations
{
    /// <summary>
    /// Puts the credits, in the order given, on the dues with the oldest due date first. Dues of one date
    /// keep their order.
    /// </summary>
    public static Allocation OldestDueFirst(IEnumerable<DueItem> dues, IEnumerable<CreditItem> credits)
    {
        List<DueItem> ordered = [.. dues.OrderBy(due => due.DueDate)];
        if (ordered.Exists(due => due.Amount.IsNegative))
        {
            throw new ArgumentException("An amount due cannot be negative.", nameof(dues));
        }

        var paid = new Centavos[ordered.Count];
        var parts = new List<AllocationPart>();
        var left = new List<CreditItem>();
        int next = 0;
        foreach (CreditItem credit in credits)
        {
            if (credit.Amount.IsNegative)
            {
                throw new ArgumentException("A credit cannot be negative.", nameof(credits));
            }

            Centavos unused = credit.Amount;
            while (unused > Centavos.Zero && next < ordered.Count)
            {
                Centavos open = ordered[next].Amount - paid[next];
                Centavos part = open < unused ? open : unused;
                if (part > Centavos.Zero)
                {
                    parts.Add(new AllocationPart(credit.Id, ordered[next].Id, part));
                    paid[next] += part;
                    unused -= part;
                }

                if (paid[next] == ordered[next].Amount)
                {
                    next++;
                }
            }

            if (unused > Centavos.Zero)
            {
                left.Add(credit with { Amount = unused });
            }
        }

        return new Allocation(parts, [.. ordered.Select((due, i) => new DueStatus(due, paid[i]))], left);
    }
}
