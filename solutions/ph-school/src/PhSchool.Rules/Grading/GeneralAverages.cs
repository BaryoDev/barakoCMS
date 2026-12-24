#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

/// <param name="Units">Needed in senior high. The school enters it, and nothing guesses it from the hours.</param>
public sealed record GradedArea(string Name, int? FinalGrade, decimal? Units = null);

public sealed record GeneralAverageResult(
    int Average,
    ExactNumber Mean,
    DescriptorBand Descriptor,
    decimal? TotalUnits,
    IReadOnlyList<OtherReading> OtherReadings,
    IReadOnlyList<AssumptionInForce> Assumptions);

public static class GeneralAverages
{
    private const string NoAverage = " There is no general average.";

    /// <summary>The average of the rounded final grades. MAPEH counts once, not once for each part.</summary>
    public static Answer<GeneralAverageResult> Compute(GradingPolicy policy, IReadOnlyList<GradedArea> areas)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<GeneralAverageResult>.Refused(TermGrading.NotNumerical(policy) + NoAverage);
        }

        if (AreaListProblem(rules, [.. areas.Select(area => area.Name)]) is string problem)
        {
            return Answer<GeneralAverageResult>.Refused(problem);
        }

        if (areas.Any(area => area.FinalGrade is < 0 or > 100))
        {
            return Answer<GeneralAverageResult>.Refused("A final grade is 0 to 100.");
        }

        bool byUnits = rules.GeneralAverage.Value == GeneralAverageMethod.WeightedByUnits;
        if (byUnits && areas.FirstOrDefault(area => area.Units is <= 0) is GradedArea zero)
        {
            return Answer<GeneralAverageResult>.Refused($"The units of {zero.Name} must be more than 0.");
        }

        List<string> held =
        [
            .. areas.Where(area => area.FinalGrade is null).Select(area => $"{area.Name} has no final grade yet."),
            .. areas.Where(area => byUnits && area.Units is null)
                .Select(area => $"{area.Name} has no units. The school must enter them, because the general average is weighted by units."),
        ];
        return held.Count > 0
            ? Answer<GeneralAverageResult>.Held(held)
            : Answer<GeneralAverageResult>.Given(Average(rules, areas, byUnits));
    }

    /// <summary>The same from the sum of the final grades and the number of learning areas.</summary>
    public static Answer<GeneralAverageResult> FromSum(GradingPolicy policy, int sum, int count)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<GeneralAverageResult>.Refused(TermGrading.NotNumerical(policy) + NoAverage);
        }

        if (count < 1)
        {
            return Answer<GeneralAverageResult>.Refused("The number of learning areas is 1 or more.");
        }

        if (sum < 0 || sum > 100L * count)
        {
            return Answer<GeneralAverageResult>.Refused($"The sum of {count} final grades is 0 to {100L * count}.");
        }

        return rules.GeneralAverage.Value == GeneralAverageMethod.WeightedByUnits
            ? Answer<GeneralAverageResult>.Held(
                "A sum does not say the units of each subject, and the general average is weighted by units. Give the subjects one by one.")
            : Answer<GeneralAverageResult>.Given(Result(rules, (ExactNumber)sum / count, null));
    }

    /// <summary>A list that would count one learning area twice, or null.</summary>
    internal static string? AreaListProblem(NumericalGrading rules, IReadOnlyList<string> names)
    {
        if (names.Count == 0)
        {
            return "Give at least one learning area.";
        }

        if (names.Any(string.IsNullOrWhiteSpace))
        {
            return "Every learning area needs a name.";
        }

        if (names.GroupBy(name => name.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(name => name.Count() > 1) is { } twice)
        {
            return $"{twice.Key} is listed twice.";
        }

        foreach (CompositeArea area in rules.CompositeAreas.Value)
        {
            if (names.FirstOrDefault(name => area.Parts.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase)) is string part)
            {
                return $"{part.Trim()} is a part of {area.Name}, which counts as one learning area. Give the final grade of {area.Name}.";
            }
        }

        return null;
    }

    private static GeneralAverageResult Average(NumericalGrading rules, IReadOnlyList<GradedArea> areas, bool byUnits)
    {
        ExactNumber UnitsOf(GradedArea area) => byUnits ? ExactNumber.From(area.Units!.Value) : 1;

        ExactNumber total = ExactNumber.Sum(areas.Select(UnitsOf));
        ExactNumber mean = ExactNumber.Sum(areas.Select(area => UnitsOf(area) * area.FinalGrade!.Value)) / total;
        return Result(rules, mean, byUnits ? areas.Sum(area => area.Units!.Value) : null);
    }

    private static GeneralAverageResult Result(NumericalGrading rules, ExactNumber mean, decimal? totalUnits)
    {
        int average = mean.RoundToWhole(rules.HalfRounding.Value);
        IEnumerable<OtherReading> others =
        [
            new(rules.HalfRounding.Key, "an exact half goes down", mean.RoundToWhole(HalfRounding.Down)),
            new(rules.HalfRounding.Key, "an exact half goes up", mean.RoundToWhole(HalfRounding.Up)),
        ];
        return new GeneralAverageResult(
            average,
            mean,
            rules.DescriptorOf(average),
            totalUnits,
            [.. others.Where(other => other.Grade != average)],
            AssumptionInForce.From([rules.HalfRounding, totalUnits is null ? null : rules.UnitsMustBeEntered]));
    }
}
