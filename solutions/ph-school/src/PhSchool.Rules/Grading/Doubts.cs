#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

/// <summary>
/// What is still open about a grade. It travels with the grade, so an average or a promotion that is built on
/// it can show what another answer would change.
/// </summary>
public sealed record Doubts(IReadOnlyList<OtherReading> OtherReadings, IReadOnlyList<AssumptionInForce> Assumptions)
{
    internal const string NoFloor = "no lowest grade at all";
    internal const string FloorOnTerms = "the lowest grade is applied to every term grade";
    internal const string FloorOnFinal = "the lowest grade is applied to the final grade";
    internal const string HalfUp = "an exact half goes up";
    internal const string HalfDown = "an exact half goes down";
    internal const string HalfToEven = "an exact half goes to the even number";

    public static Doubts None { get; } = new([], []);

    /// <summary>What is open about a whole grade when only the grade itself is known.</summary>
    /// <param name="withoutFloor">The grade that was worked out before the lowest grade of a report card came in, if it is known.</param>
    public static Doubts OfPrinted(NumericalGrading rules, int grade, int? withoutFloor = null)
    {
        int lowest = rules.MinimumGrade.Value;
        bool hasFloor = rules.Transmutation.Value is null;
        bool raised = withoutFloor < grade;
        bool below = hasFloor && grade < lowest;
        bool mayBeRaised = hasFloor && grade == lowest && withoutFloor is null;
        if (!raised && !below && !mayBeRaised)
        {
            return None;
        }

        List<OtherReading> readings = [];
        if (raised)
        {
            readings.Add(new(rules.MinimumGrade.Key, NoFloor, withoutFloor!.Value));
        }

        if (below)
        {
            readings.Add(new(rules.FloorPlace.Key, FloorOnFinal, lowest));
        }

        return new(readings, AssumptionInForce.From([rules.MinimumGrade, rules.FloorPlace]));
    }

    /// <summary>The same for a grade that was typed with decimals. An exact half could have gone the other way.</summary>
    public static Doubts OfTyped(NumericalGrading rules, decimal typed, int? withoutFloor = null)
    {
        ExactNumber exact = ExactNumber.From(typed);
        int grade = exact.RoundToWhole(rules.HalfRounding.Value);
        Doubts printed = OfPrinted(rules, grade, withoutFloor);
        List<OtherReading> halves = [.. HalfReadings(rules, exact).Where(reading => reading.Grade != grade)];
        return halves.Count == 0
            ? printed
            : new([.. printed.OtherReadings, .. halves], Merge(printed.Assumptions, AssumptionInForce.From([rules.HalfRounding])));
    }

    internal static IEnumerable<OtherReading> HalfReadings(NumericalGrading rules, ExactNumber exact) =>
        HalfAnswers(rules).Select(answer => new OtherReading(answer.Key, answer.Choice, exact.RoundToWhole(answer.HalfIn(rules))));

    internal static IReadOnlyList<OpenAnswer> HalfAnswers(NumericalGrading rules) =>
        [new(rules.HalfRounding.Key, HalfDown), new(rules.HalfRounding.Key, HalfUp), new(rules.HalfRounding.Key, HalfToEven)];

    internal static string InWords(HalfRounding half) => half switch
    {
        HalfRounding.Up => HalfUp,
        HalfRounding.Down => HalfDown,
        _ => HalfToEven,
    };

    internal static IReadOnlyList<AssumptionInForce> Merge(params IEnumerable<IEnumerable<AssumptionInForce>> lists) =>
        [.. lists.SelectMany(list => list).DistinctBy(assumption => assumption.Key)];

    /// <summary>
    /// Every other answer that at least one of the grades has a reading for, each once, and every way an exact
    /// half can go, because what is built on the grades is rounded again.
    /// </summary>
    internal static IReadOnlyList<OpenAnswer> AnswersIn(NumericalGrading rules, IEnumerable<Doubts> grades) =>
        [.. HalfAnswers(rules).Concat(grades.SelectMany(doubts => doubts.OtherReadings).Select(reading => new OpenAnswer(reading.Key, reading.Choice))).Distinct()];

    /// <summary>The grade under another answer. It is the same grade when that answer does not touch it.</summary>
    internal int Under(OpenAnswer answer, int grade) =>
        OtherReadings.FirstOrDefault(reading => reading.Key == answer.Key && reading.Choice == answer.Choice)?.Grade ?? grade;
}

/// <summary>Another answer to an open question.</summary>
internal readonly record struct OpenAnswer(string Key, string Choice)
{
    /// <summary>An answer about halves holds at every step, not only where the grade it came with was rounded.</summary>
    public HalfRounding HalfIn(NumericalGrading rules) =>
        Choice.EndsWith(Doubts.HalfUp, StringComparison.Ordinal) ? HalfRounding.Up
        : Choice.EndsWith(Doubts.HalfDown, StringComparison.Ordinal) ? HalfRounding.Down
        : Choice.EndsWith(Doubts.HalfToEven, StringComparison.Ordinal) ? HalfRounding.ToEven
        : rules.HalfRounding.Value;
}
