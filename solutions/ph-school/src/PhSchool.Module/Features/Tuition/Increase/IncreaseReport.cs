using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Features.Tuition.Increase;

/// <summary>Adds up one year's tuition increase and says what is missing. It only reports.</summary>
internal static class IncreaseReport
{
    private static readonly RuleReference KeepsTheRecord = RuleReference.From(Ra12327.PaymentPeriod)!;

    public static Response None(SchoolYear year) => new(
        year.ToString(), false, null, null, 0, null, [], [],
        [new Flag("tuition.increase.not-recorded", "No tuition increase is recorded for this year. If tuition went up, enter it.")],
        KeepsTheRecord);

    /// <param name="year">The school year of the increase.</param>
    /// <param name="increase">The increase.</param>
    /// <param name="uses">Everything its money was spent on.</param>
    /// <param name="today">A consultation after this day has not been held yet.</param>
    public static Response Of(SchoolYear year, Content increase, IReadOnlyList<Content> uses, DateOnly today)
    {
        var read = new EntryReader(increase, SchoolTypes.TuitionIncrease);
        var consultation = new Consultation(read.Date("ConsultedOn"), read.Text("WhoWasTold"), read.Text("Evidence"));
        var broughtIn = read.Pesos("AmountBroughtIn");
        var spent = uses
            .Select(u => new EntryReader(u, SchoolTypes.TuitionIncreaseUse))
            .Select(u => (Entry: u, Use: u.RequiredChoice("Use", Choices.IncreaseUses), Amount: u.RequiredPesos("Amount")))
            .ToList();
        var used = Sum(spent.Select(s => s.Amount));
        var minimums = UseMinimum.All.Select(m => ToMinimum(m, broughtIn, Sum(spent.Where(s => s.Use == m.Use).Select(s => s.Amount)))).ToList();
        return new Response(
            year.ToString(),
            true,
            consultation,
            broughtIn?.Pesos,
            used.Pesos,
            broughtIn is { } amount ? (amount - used).Pesos : null,
            minimums,
            [
                .. spent.OrderBy(s => s.Entry.Date("SpentOn")).ThenBy(s => s.Entry.EntryId).Select(s => new Spending(
                    s.Entry.EntryId, s.Use.ToString(), s.Amount.Pesos, s.Entry.Date("SpentOn"), s.Entry.RequiredText("Description"), s.Entry.Text("Evidence"))),
            ],
            [.. ConsultationFlags(consultation, today), .. MoneyFlags(broughtIn, used, minimums)],
            KeepsTheRecord);
    }

    private static Minimum ToMinimum(UseMinimum minimum, Centavos? broughtIn, Centavos used)
    {
        var rule = RuleReference.From(minimum.Source)!;
        if (broughtIn is not { } amount)
        {
            return new Minimum(minimum.Use.ToString(), minimum.Percent, null, used.Pesos, null, null, rule);
        }

        var least = minimum.Of(amount);
        var missing = least > used ? least - used : Centavos.Zero;
        return new Minimum(minimum.Use.ToString(), minimum.Percent, least.Pesos, used.Pesos, missing.Pesos, missing == Centavos.Zero, rule);
    }

    private static IEnumerable<Flag> ConsultationFlags(Consultation held, DateOnly today)
    {
        if (held.HeldOn is not { } on)
        {
            yield return new Flag("tuition.consultation.date-missing", "The date of the consultation with parents is not recorded.");
        }
        else if (on > today)
        {
            yield return new Flag("tuition.consultation.not-held-yet", "The date of the consultation with parents has not come yet.");
        }

        if (held.WhoWasTold is null)
        {
            yield return new Flag("tuition.consultation.who-missing", "Who was told of the increase is not recorded.");
        }

        if (held.Evidence is null)
        {
            yield return new Flag("tuition.consultation.evidence-missing", "No evidence of the consultation is recorded, such as where the signed minutes are kept.");
        }
    }

    private static IEnumerable<Flag> MoneyFlags(Centavos? broughtIn, Centavos used, IEnumerable<Minimum> minimums)
    {
        if (broughtIn is not { } amount)
        {
            yield return new Flag("tuition.increase.amount-missing", "How much the increase brought in is not recorded, so its use cannot be checked.");
            yield break;
        }

        foreach (var minimum in minimums.Where(m => m.IsMet == false))
        {
            yield return new Flag(
                "tuition.increase.below-minimum",
                FormattableString.Invariant($"{minimum.Use}: PHP {minimum.Used:N2} is recorded, and {minimum.Percent}% of the increase is PHP {minimum.Least:N2}. PHP {minimum.Short:N2} is missing."));
        }

        if (used > amount)
        {
            yield return new Flag("tuition.increase.used-more-than-brought-in", $"The uses add up to PHP {used}, which is more than the PHP {amount} the increase brought in.");
        }
    }

    private static Centavos Sum(IEnumerable<Centavos> amounts) => amounts.Aggregate(Centavos.Zero, (sum, a) => sum + a);
}
