using System.Globalization;
using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading.ReportCard;

/// <summary>Turns grades and ratings into what one report card prints.</summary>
public static class ReportCards
{
    public static Setting<string> Layout { get; } = new(
        "sf9.layout",
        "the school's own layout",
        GradingSources.NotFound,
        "The official SF9 for three terms, its core values words and its signatures have not been seen.");

    public static Setting<string> Issued { get; } = new(
        "sf9.issued", "after each term, with attendance", GradingSources.ReportCard);

    /// <summary>More rows than this do not fit on one page.</summary>
    public const int MostGradeRows = 16;

    public const int MostRatingRows = 9;

    public static Answer<ReportCard> Numerical(GradingPolicy policy, NumericalCardInput input)
    {
        if (policy.Numerical is not NumericalGrading rules)
        {
            return Answer<ReportCard>.Refused(TermGrading.NotNumerical(policy));
        }

        if ((Problem(policy, input.Section, input.ThroughTerm, input.Lines.Count, MostGradeRows)
            ?? AttendanceProblem(policy, input.Attendance)) is string problem)
        {
            return Answer<ReportCard>.Refused(problem);
        }

        Answer<CardGrades> grades = CardGrades.WorkOut(policy, input);
        return grades.IsGiven
            ? Answer<ReportCard>.Given(CardOf(policy, rules, input, grades.Value))
            : Answer<ReportCard>.Refused(grades.Reasons);
    }

    private static ReportCard CardOf(GradingPolicy policy, NumericalGrading rules, NumericalCardInput input, CardGrades grades)
    {
        List<string> notes = [];
        List<CardRow> rows = [.. grades.Areas.Select(area => Row(rules, area, policy.Terms.Value, input.ThroughTerm, notes))];
        return new ReportCard(
            IsDescriptive: false,
            policy.GradeLevel.Value <= 3 ? "Learner's Progress Report" : "Learner's Performance Report",
            input.School,
            input.Learner,
            input.Section,
            input.ThroughTerm,
            rows,
            grades.Average is GeneralAverageResult average ? Whole(average.Average) : "",
            [.. input.Attendance.Where(term => term.Term <= input.ThroughTerm)],
            [.. FloorNotes(rules, grades.Areas), .. OutsideNotes(grades.Areas), .. notes, .. grades.Notes],
            Remark(grades.Promotion, input.Decision),
            string.Join("   ", rules.Descriptors.Value.Select(band => $"{band.Lowest}-{band.Highest} {band.English} ({band.Filipino})")),
            input.SchoolHeadName ?? "",
            input.Comment ?? "")
        {
            StaffNotes = grades.StaffNotes,
            AverageResult = grades.Average,
            PromotionResult = grades.Promotion,
        };
    }

    public static Answer<ReportCard> Descriptive(GradingPolicy policy, DescriptiveCardInput input)
    {
        if (policy.Descriptive is not DescriptiveGrading rules)
        {
            return Answer<ReportCard>.Refused($"{policy.GradeLevel} in school year {policy.SchoolYear} is graded with numbers.");
        }

        List<string> problems = [.. input.Lines.SelectMany(line => KeyStageOne.Problems(policy, line))];
        problems.AddRange(input.Lines.GroupBy(line => LearningAreas.OneName(line.Area), StringComparer.Ordinal)
            .Where(area => area.Count() > 1)
            .Select(area => $"{area.First().Area} is on the card twice."));
        if ((Problem(policy, input.Section, input.ThroughTerm, input.Lines.Count, MostRatingRows)
            ?? AttendanceProblem(policy, input.Attendance)) is string problem)
        {
            problems.Insert(0, problem);
        }

        if (problems.Count > 0)
        {
            return Answer<ReportCard>.Refused(problems);
        }

        List<string> notes = [];
        List<CardRow> rows = [.. input.Lines.Select(line => Row(rules, line, policy.Terms.Value, input.ThroughTerm, notes))];
        return Answer<ReportCard>.Given(new ReportCard(
            IsDescriptive: true,
            "Learner's Progress Report",
            input.School,
            input.Learner,
            input.Section,
            input.ThroughTerm,
            rows,
            GeneralAverage: "",
            [.. input.Attendance.Where(term => term.Term <= input.ThroughTerm)],
            notes,
            Remark: "",
            string.Join("   ", rules.Ratings.Value.Select(rating => $"{rating.Code} {rating.English} ({rating.Filipino})")),
            input.SchoolHeadName ?? "",
            input.Comment ?? ""));
    }

    private static string? Problem(GradingPolicy policy, Section section, int throughTerm, int rows, int most)
    {
        if (section.GradeLevel != policy.GradeLevel || section.SchoolYear != policy.SchoolYear)
        {
            return $"The section is in {section.GradeLevel}, school year {section.SchoolYear}, but the rules are for {policy.GradeLevel}, {policy.SchoolYear}.";
        }

        if (throughTerm < 1 || throughTerm > policy.Terms.Value)
        {
            return $"A card is issued after term 1 to {policy.Terms.Value}.";
        }

        return rows is 0 || rows > most ? $"One page holds 1 to {most} rows, and there are {rows}." : null;
    }

    private static string? AttendanceProblem(GradingPolicy policy, IReadOnlyList<TermAttendance> attendance)
    {
        if (attendance.Any(term => term.Term < 1 || term.Term > policy.Terms.Value) || attendance.DistinctBy(term => term.Term).Count() != attendance.Count)
        {
            return $"Attendance is for term 1 to {policy.Terms.Value}, each once.";
        }

        if (attendance.Any(term => term.ClassDays < 0 || term.Present < 0 || term.Absent < 0 || term.Late < 0))
        {
            return "A number of days or times in the attendance is below 0.";
        }

        return attendance.FirstOrDefault(term => (term.Present ?? 0) + (term.Absent ?? 0) > term.ClassDays) is TermAttendance wrong
            ? $"The days present and absent in term {wrong.Term} are more than its {wrong.ClassDays} class days."
            : null;
    }

    private static CardRow Row(NumericalGrading rules, CardArea area, int terms, int throughTerm, List<string> notes)
    {
        string name = area.Line.LearningArea;
        string[] printed = new string[terms];
        int? latest = null;
        for (int term = 1; term <= terms; term++)
        {
            TermMark? mark = area.Marks.FirstOrDefault(mark => mark.Term == term);
            printed[term - 1] = term <= throughTerm && mark?.Grade is not null ? Whole(Printed(rules, mark)) + (mark.Outside is null ? "" : "*") : "";
            latest = term == throughTerm && mark?.Grade is not null ? Printed(rules, mark) : latest;
            if (term <= throughTerm && mark?.Grade is null)
            {
                notes.Add(WhyBlank(area, term, mark));
            }
        }

        FinalGradeResult? final = area.Final;
        int? described = final is null ? (throughTerm == terms ? null : latest) : rules.Floored(FloorPlace.PrintedCard, final.Grade);
        return new CardRow(
            area.Line.IsPart ? "   " + name : name,
            printed,
            final is null ? "" : Whole(described!.Value),
            described is int value ? rules.DescriptorOf(value).English : "",
            final is null || area.Line.IsPart ? "" : final.Passed ? "Passed" : "Did not pass");
    }

    private static string WhyBlank(CardArea area, int term, TermMark? mark)
    {
        string where = $"{area.Line.LearningArea}, Term {term}: ";
        return area.Line.TermsTaught is IReadOnlyList<int> taught && !taught.Contains(term) ? where + "not taught this term."
            : area.IsComposite ? $"{area.Line.LearningArea}: {mark?.HeldBecause}"
            : mark is null ? where + "not graded this term."
            : $"{where}no grade yet. {mark.HeldBecause}".TrimEnd();
    }

    private static IEnumerable<string> FloorNotes(NumericalGrading rules, IReadOnlyList<CardArea> areas)
    {
        List<string> floored = [];
        foreach (CardArea area in areas)
        {
            // The grade of a whole area is an average, so what was raised in it is told for its parts.
            List<int> terms = [.. area.Marks
                .Where(mark => mark.Grade is int grade && (Printed(rules, mark) != grade || (mark.FloorUsed && !area.IsComposite)))
                .Select(mark => mark.Term)];
            floored.AddRange(terms.Count == 0 ? [] : [$"{area.Line.LearningArea}, Term {string.Join(", ", terms)}"]);
            floored.AddRange(area.Final is FinalGradeResult final && rules.Floored(FloorPlace.PrintedCard, final.Grade) > final.BeforeFloor
                ? [$"{area.Line.LearningArea}, final grade"]
                : []);
        }

        return floored.Count == 0
            ? []
            : [$"{rules.MinimumGrade.Value} is the lowest term or final grade this card prints. It was used for {string.Join("; ", floored)}."];
    }

    private static IEnumerable<string> OutsideNotes(IReadOnlyList<CardArea> areas)
    {
        List<string> outside = [.. areas.SelectMany(area => area.Line.Terms
            .Where(mark => mark is { Outside: not null, Grade: not null })
            .Select(mark => $"{area.Line.LearningArea}, Term {mark.Term} ({mark.Outside!.School})"))];
        return outside.Count == 0 ? [] : [$"* Grade given by another school, printed as it was given: {string.Join("; ", outside)}."];
    }

    private static CardRow Row(DescriptiveGrading rules, DescriptiveRecord line, int terms, int throughTerm, List<string> notes)
    {
        string[] printed = new string[terms];
        for (int term = 1; term <= terms; term++)
        {
            string? code = term <= throughTerm && term <= line.TermCodes.Count ? line.TermCodes[term - 1] : null;
            printed[term - 1] = CodeOf(rules, code);
            if (code is null && term <= throughTerm)
            {
                notes.Add($"{line.Area}, Term {term}: no rating yet.");
            }
        }

        string yearEnd = throughTerm == terms ? CodeOf(rules, line.YearEndCode) : "";
        if (throughTerm == terms && yearEnd.Length == 0)
        {
            notes.Add($"{line.Area}: no year-end rating yet.");
        }

        return new CardRow(line.Area, printed, yearEnd, "", line.Narrative ?? "");
    }

    private static string CodeOf(DescriptiveGrading rules, string? code) => code is null ? "" : rules.Find(code)!.Code;

    /// <summary>A grade from another school is printed as it was given.</summary>
    private static int Printed(NumericalGrading rules, TermMark mark) =>
        mark.Outside is null ? rules.Floored(FloorPlace.PrintedCard, mark.Grade!.Value) : mark.Grade!.Value;

    private static string Remark(PromotionResult? promotion, SchoolHeadDecision? decision) => promotion switch
    {
        null => "",
        { IsFinal: false } when decision is not null => $"{Words(decision.Outcome)}, by decision of the school head on {decision.DecidedOn:yyyy-MM-dd}",
        { IsFinal: false } => "For the school head to decide",
        { Outcome: PromotionOutcome.SummerRemedialClass } => "For the Summer Remedial Class: " + string.Join(", ", promotion.FailedAreas),
        { Outcome: PromotionOutcome.ConditionallyPromoted } => "Conditionally promoted. Back subjects: " + string.Join(", ", promotion.BackSubjects),
        _ => Words(promotion.Outcome),
    };

    private static string Words(PromotionOutcome outcome) => outcome switch
    {
        PromotionOutcome.Promoted => "Promoted",
        PromotionOutcome.SummerRemedialClass => "For the Summer Remedial Class",
        PromotionOutcome.ConditionallyPromoted => "Conditionally promoted",
        PromotionOutcome.Retained => "Retained",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };

    private static string Whole(int grade) => grade.ToString(CultureInfo.InvariantCulture);
}
