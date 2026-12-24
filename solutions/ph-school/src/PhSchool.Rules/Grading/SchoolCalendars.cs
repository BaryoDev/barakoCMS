using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

public sealed record TermDates(int Term, DateOnly First, DateOnly Last, int ClassDays);

/// <summary>The first and the last day the law lets a school year begin.</summary>
public sealed record StartWindow(DateOnly Earliest, DateOnly Latest);

/// <summary>The End-of-Term Block closes a term. How long it is differs, so its first day is not known.</summary>
public sealed record EndOfTermRule(int FewestDays, int MostDays, int ProgressReportsOnDay);

/// <summary>What is known about the calendar of a school year. <c>Terms</c> is empty when no dates are out.</summary>
public sealed record SchoolCalendarFacts(
    SchoolYear SchoolYear,
    Setting<int> TermCount,
    Setting<IReadOnlyList<TermDates>> Terms,
    Setting<EndOfTermRule> EndOfTerm,
    Setting<int> MostClassDays,
    Setting<int> FewestClassDays,
    Setting<StartWindow> Start)
{
    public int? TotalClassDays => Terms.Value.Count == 0 ? null : Terms.Value.Sum(term => term.ClassDays);
}

/// <param name="Problems">Against the law.</param>
/// <param name="Warnings">Worth asking about.</param>
public sealed record CalendarCheck(IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings);

public static class SchoolCalendars
{
    public static Setting<int> ThreeTerms { get; } = new(
        "terms.count",
        3,
        GradingSources.ThreeTerms,
        "A private school may keep another calendar. How grades are averaged over quarters or semesters is not known.");

    public static Answer<SchoolCalendarFacts> For(SchoolYear schoolYear)
    {
        if (schoolYear.StartYear is < GradingPolicyTable.FirstYear or > GradingPolicyTable.LastYear)
        {
            return Answer<SchoolCalendarFacts>.Refused($"Nothing is on file about the calendar of school year {schoolYear}.");
        }

        return Answer<SchoolCalendarFacts>.Given(new SchoolCalendarFacts(
            schoolYear,
            ThreeTerms,
            schoolYear.StartYear == 2026 ? Terms2026 : NoTermsYet(schoolYear),
            new("terms.endBlock", new EndOfTermRule(8, 10, 6), GradingSources.ThreeTerms),
            new("classDays.max", 220, GradingSources.MostClassDays),
            new("classDays.min", 200, GradingSources.NotFound, "RA 7797 names 200 only in its title. The fewest days a private school needs was not found."),
            new(
                "sy.start",
                new StartWindow(FirstMondayOfJune(schoolYear.StartYear), new DateOnly(schoolYear.StartYear, 8, 31)),
                GradingSources.SchoolYearStart)));
    }

    public static CalendarCheck Check(SchoolCalendarFacts facts, int? classDays, DateOnly? startsOn, int? terms)
    {
        List<string> problems = [];
        List<string> warnings = [];
        if (classDays > facts.MostClassDays.Value)
        {
            problems.Add($"{classDays} class days are more than the {facts.MostClassDays.Value} the law allows.");
        }

        if (classDays < facts.FewestClassDays.Value)
        {
            warnings.Add($"{classDays} class days are fewer than {facts.FewestClassDays.Value}. {facts.FewestClassDays.OpenQuestion}");
        }

        StartWindow window = facts.Start.Value;
        if (startsOn < window.Earliest || startsOn > window.Latest)
        {
            problems.Add($"The school year must start from {window.Earliest:yyyy-MM-dd} to {window.Latest:yyyy-MM-dd}.");
        }

        if (terms is not null && terms != facts.TermCount.Value)
        {
            warnings.Add($"The grading rules are written for {facts.TermCount.Value} terms. {facts.TermCount.OpenQuestion}");
        }

        return new CalendarCheck(problems, warnings);
    }

    private static DateOnly FirstMondayOfJune(int year)
    {
        DateOnly first = new(year, 6, 1);
        return first.AddDays(((int)DayOfWeek.Monday - (int)first.DayOfWeek + 7) % 7);
    }

    private static Setting<IReadOnlyList<TermDates>> Terms2026 { get; } = new(
        "terms.dates.SY2026-27",
        [
            new(1, new DateOnly(2026, 6, 8), new DateOnly(2026, 9, 15), 69),
            new(2, new DateOnly(2026, 9, 16), new DateOnly(2026, 12, 18), 65),
            new(3, new DateOnly(2027, 1, 4), new DateOnly(2027, 4, 8), 67),
        ],
        GradingSources.ThreeTerms);

    private static Setting<IReadOnlyList<TermDates>> NoTermsYet(SchoolYear schoolYear) => new(
        $"terms.dates.SY{schoolYear.StartYear}-{(schoolYear.StartYear + 1) % 100:00}",
        [],
        GradingSources.NotFound,
        "DepEd has not issued the dates as far as was found. The school enters its own.");
}
