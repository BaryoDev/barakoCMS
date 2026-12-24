namespace PhSchool.Rules.Ledger;

/// <summary>Number 0 is the down payment.</summary>
public sealed record Instalment(int Number, DateOnly DueDate, Centavos Amount);

public sealed record DownPayment(DateOnly DueDate, Centavos Amount);

/// <summary>Who carries the centavos left over when a total does not divide evenly. School policy.</summary>
public enum RemainderPlacement
{
    /// <summary>One extra centavo on each of the first instalments.</summary>
    FirstInstalments,

    /// <summary>All of it on the last instalment.</summary>
    LastInstalment,
}

public sealed record InstalmentPlan(IReadOnlyList<Instalment> Instalments)
{
    public Centavos Total => Instalments.Aggregate(Centavos.Zero, (sum, instalment) => sum + instalment.Amount);

    /// <summary>Splits a total over the due dates, after the down payment if there is one. The parts sum to the total.</summary>
    public static InstalmentPlan Split(
        Centavos total,
        IReadOnlyList<DateOnly> dueDates,
        RemainderPlacement remainder,
        DownPayment? downPayment = null)
    {
        if (dueDates.Count == 0)
        {
            throw new ArgumentException("A plan needs at least one due date.", nameof(dueDates));
        }

        if (dueDates.Zip(dueDates.Skip(1)).Any(pair => pair.Second <= pair.First) || downPayment?.DueDate > dueDates[0])
        {
            throw new ArgumentException("Due dates must be in order, with the down payment first.", nameof(dueDates));
        }

        Centavos down = downPayment?.Amount ?? Centavos.Zero;
        if (total.IsNegative || down.IsNegative || down > total)
        {
            throw new ArgumentException("The total cannot be negative, and the down payment must be between zero and the total.", nameof(total));
        }

        var instalments = new List<Instalment>();
        if (downPayment is not null)
        {
            instalments.Add(new Instalment(0, downPayment.DueDate, down));
        }

        (long share, long extra) = Math.DivRem((total - down).Value, dueDates.Count);
        for (int i = 0; i < dueDates.Count; i++)
        {
            long added = remainder switch
            {
                RemainderPlacement.FirstInstalments => i < extra ? 1 : 0,
                RemainderPlacement.LastInstalment => i == dueDates.Count - 1 ? extra : 0,
                _ => throw new ArgumentOutOfRangeException(nameof(remainder)),
            };
            instalments.Add(new Instalment(i + 1, dueDates[i], new Centavos(share + added)));
        }

        return new InstalmentPlan(instalments);
    }
}
