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
    /// <summary>The average of the rounded final grades. MAPEH counts once, not once for each part.</summary>
    public static Answer<GeneralAverageResult> Compute(GradingPolicy policy, IReadOnlyList<GradedArea> areas)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<GeneralAverageResult>.Refused(TermGrading.NotNumerical(policy) + " There is no general average.");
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
        HalfRounding half = rules.HalfRounding.Value;
        int average = mean.RoundToWhole(half);
        int down = mean.RoundToWhole(HalfRounding.Down);
        int up = mean.RoundToWhole(HalfRounding.Up);
        IEnumerable<OtherReading> others =
        [
            new(rules.HalfRounding.Key, "an exact half goes down", down),
            new(rules.HalfRounding.Key, "an exact half goes up", up),
        ];
        return new GeneralAverageResult(
            average,
            mean,
            rules.DescriptorOf(average),
            byUnits ? areas.Sum(area => area.Units!.Value) : null,
            [.. others.Where(other => other.Grade != average)],
            AssumptionInForce.From([rules.HalfRounding, byUnits ? rules.UnitsMustBeEntered : null]));
    }
}
