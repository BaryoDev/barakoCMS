using PhSchool.Module.ContentTypes;
using PhSchool.Rules;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Features.Tuition.Increase;

/// <summary>The least part of a tuition increase that has to go to one use, with the text that says so.</summary>
internal sealed record UseMinimum(IncreaseUse Use, int Percent, RuleSource Source)
{
    /// <summary>The section that names both minimums, summarised in docs/sources.md.</summary>
    public static readonly IReadOnlyList<UseMinimum> All =
    [
        new(IncreaseUse.PayAndBenefits, 70, Ra12327.PaymentPeriod),
        new(IncreaseUse.FacilitiesAndOperatingCosts, 20, Ra12327.PaymentPeriod),
    ];

    /// <summary>The fewest centavos that are at least the percentage. A part of a centavo counts as a whole one.</summary>
    public Centavos Of(Centavos broughtIn) => new((long)((((Int128)broughtIn.Value * Percent) + 99) / 100));
}
