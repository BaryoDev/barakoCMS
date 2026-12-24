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

        if (Problem(policy, input.Section, input.ThroughTerm, input.Lines.Count, MostGradeRows) is string problem)
        {
            return Answer<ReportCard>.Refused(problem);
        }

        bool yearEnd = input.ThroughTerm == policy.Terms.Value;
        List<string> notes = [];
        List<CardRow> rows = [.. input.Lines.Select(line => Row(rules, line, policy.Terms.Value, input.ThroughTerm, notes))];
        if (yearEnd && input.GeneralAverage is null)
        {
            notes.Add("General average: not worked out yet.");
        }

        IEnumerable<string> floored = input.Lines.SelectMany(line => line.Terms
            .Where(mark => mark.Term <= input.ThroughTerm && FloorShows(rules, mark))
            .Select(mark => $"{line.LearningArea}, Term {mark.Term}"));
        if (floored.Any())
        {
            notes.Insert(0, $"{rules.MinimumGrade.Value} is the lowest grade this card prints. It was used for {string.Join("; ", floored)}.");
        }

        return Answer<ReportCard>.Given(new ReportCard(
            IsDescriptive: false,
            policy.GradeLevel.Value <= 3 ? "Learner's Progress Report" : "Learner's Performance Report",
            input.School,
            input.Learner,
            input.Section,
            input.ThroughTerm,
            rows,
            yearEnd && input.GeneralAverage is GeneralAverageResult average ? Whole(average.Average) : "",
            [.. input.Attendance.Where(term => term.Term <= input.ThroughTerm)],
            notes,
            yearEnd ? Remark(input.Promotion) : "",
            string.Join("   ", rules.Descriptors.Value.Select(band => $"{band.Lowest}-{band.Highest} {band.English} ({band.Filipino})")),
            input.SchoolHeadName ?? "",
            input.Comment ?? ""));
    }

    public static Answer<ReportCard> Descriptive(GradingPolicy policy, DescriptiveCardInput input)
    {
        if (policy.Descriptive is not DescriptiveGrading rules)
        {
            return Answer<ReportCard>.Refused($"{policy.GradeLevel} in school year {policy.SchoolYear} is graded with numbers.");
        }

        List<string> problems = [.. input.Lines.SelectMany(line => KeyStageOne.Problems(policy, line))];
        if (Problem(policy, input.Section, input.ThroughTerm, input.Lines.Count, MostRatingRows) is string problem)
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

    private static CardRow Row(NumericalGrading rules, GradeLine line, int terms, int throughTerm, List<string> notes)
    {
        string[] printed = new string[terms];
        int? latest = null;
        int notesBefore = notes.Count;
        for (int term = 1; term <= terms; term++)
        {
            TermMark? mark = line.Terms.FirstOrDefault(mark => mark.Term == term);
            printed[term - 1] = "";
            if (term > throughTerm)
            {
                continue;
            }

            if (mark?.Grade is not int grade)
            {
                notes.Add(mark is null
                    ? $"{line.LearningArea}, Term {term}: not graded this term."
                    : $"{line.LearningArea}, Term {term}: no grade yet. {mark.HeldBecause}".TrimEnd());
                continue;
            }

            latest = Printed(rules, grade);
            printed[term - 1] = Whole(latest.Value);
        }

        bool yearEnd = throughTerm == terms;
        FinalGradeResult? final = yearEnd ? line.Final : null;
        if (yearEnd && final is null && notes.Count == notesBefore)
        {
            notes.Add($"{line.LearningArea}: no final grade yet.");
        }

        int? described = final is null ? (yearEnd ? null : latest) : Printed(rules, final.Grade);
        return new CardRow(
            line.IsPart ? "   " + line.LearningArea : line.LearningArea,
            printed,
            final is null ? "" : Whole(Printed(rules, final.Grade)),
            described is int value ? rules.DescriptorOf(value).English : "",
            final is null || line.IsPart ? "" : final.Passed ? "Passed" : "Did not pass");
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
        return new CardRow(line.Area, printed, yearEnd, "", line.Narrative ?? "");
    }

    private static string CodeOf(DescriptiveGrading rules, string? code) => code is null ? "" : rules.Find(code)!.Code;

    private static int Printed(NumericalGrading rules, int grade) => rules.Floored(FloorPlace.PrintedCard, grade);

    private static bool FloorShows(NumericalGrading rules, TermMark mark) =>
        mark.FloorUsed || (mark.Grade is int grade && Printed(rules, grade) != grade);

    private static string Remark(PromotionResult? promotion) => promotion switch
    {
        null => "",
        { IsFinal: false } => "For the school head to decide",
        { Outcome: PromotionOutcome.Promoted } => "Promoted",
        { Outcome: PromotionOutcome.SummerRemedialClass } => "For the Summer Remedial Class: " + string.Join(", ", promotion.FailedAreas),
        { Outcome: PromotionOutcome.ConditionallyPromoted } => "Conditionally promoted. Back subjects: " + string.Join(", ", promotion.BackSubjects),
        { Outcome: PromotionOutcome.Retained } => "Retained",
        _ => throw new ArgumentOutOfRangeException(nameof(promotion)),
    };

    private static string Whole(int grade) => grade.ToString(CultureInfo.InvariantCulture);
}
