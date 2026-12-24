using System.Globalization;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>What goes into one blank, and what a person should know about it.</summary>
internal sealed record FormValues(FormObject Data, IReadOnlyList<string> Notes);

/// <summary>The made-up class in the shape each official blank asks for.</summary>
internal static class BlankValues
{
    private static readonly DateOnly MeasuredOn = new(2027, 6, 14);

    /// <summary>Made up. Someone who enrolled later has none.</summary>
    private static readonly Dictionary<string, (decimal Kilos, decimal Metres)> Measured = new()
    {
        ["learner-1"] = (38.5m, 1.46m),
        ["learner-2"] = (41m, 1.5m),
        ["learner-3"] = (36.2m, 1.44m),
        ["learner-4"] = (44.8m, 1.53m),
        ["learner-5"] = (39.7m, 1.48m),
        ["learner-6"] = (37.4m, 1.45m),
        ["learner-7"] = (42.6m, 1.52m),
        ["learner-8"] = (40.1m, 1.49m),
        ["learner-9"] = (43.3m, 1.51m),
        ["learner-10"] = (36.9m, 1.43m),
    };

    public static FormValues Promotion(DemoState state, Learner chosen)
    {
        Learner[] learners = Listed(state);
        Dictionary<string, YearEnd> years = learners.ToDictionary(l => l.Id, l => Grades.EndOfYear(state, l.Id));
        FormObject data = FormData.Object(
            ("school", School(state)),
            ("schoolYear", FormData.Text(Year(state))),
            ("curriculum", FormData.Blank),
            ("gradeLevel", FormData.Text($"Grade {state.Section.GradeLevel.Value}")),
            ("section", FormData.Text(state.Section.Name)),
            ("boys", FormData.List(learners.Where(l => l.Sex == Sex.Male).Select(Line))),
            ("girls", FormData.List(learners.Where(l => l.Sex == Sex.Female).Select(Line))),
            ("learnerCount", FormData.Object(
                ("boys", FormData.Number(learners.Count(l => l.Sex == Sex.Male))),
                ("girls", FormData.Number(learners.Count(l => l.Sex == Sex.Female))),
                ("all", FormData.Number(learners.Length)))),
            ("summary", Actions(learners, years)),
            ("adviser", FormData.Text(state.Section.AdviserName)),
            ("schoolHead", FormData.Blank));
        return new FormValues(data, [.. NoLrn(learners), .. AboutTheYear(learners, years)]);

        FormData Line(Learner learner) => FormData.Object(
            ("lrn", FormData.Text(learner.Lrn)),
            ("name", FormData.Text(FullName(learner))),
            ("generalAverage", FormData.Number(years[learner.Id].Average?.Average)),
            ("actionTaken", FormData.Text(PrintedAction(years[learner.Id]))),
            ("areasNotMet", FormData.Blank));
    }

    /// <summary>The form is for the whole school. The made-up school has this one class.</summary>
    public static FormValues SchoolPromotion(DemoState state, Learner chosen)
    {
        const int gradeColumns = 6;
        Learner[] learners = Listed(state);
        Dictionary<string, YearEnd> years = learners.ToDictionary(l => l.Id, l => Grades.EndOfYear(state, l.Id));
        FormData counts = Actions(learners, years);
        FormObject data = FormData.Object(
            ("school", FormData.Object([.. School(state).Fields.Select(p => (p.Key, p.Value)), ("totals", counts)])),
            ("schoolYear", FormData.Text(Year(state))),
            ("schoolHead", FormData.Blank),
            ("grades", FormData.List(Enumerable.Repeat(FormData.Blank, gradeColumns - 1).Prepend(counts))));
        return new FormValues(data, [.. AboutTheYear(learners, years)]);
    }

    public static FormValues Health(DemoState state, Learner chosen)
    {
        Learner[] learners = Listed(state);
        FormObject data = FormData.Object(
            ("school", School(state)),
            ("gradeLevel", FormData.Number(state.Section.GradeLevel.Value)),
            ("section", FormData.Text(state.Section.Name)),
            ("trackStrand", FormData.Blank),
            ("schoolYear", FormData.Text(Year(state))),
            ("boys", FormData.List(learners.Where(l => l.Sex == Sex.Male).Select(HealthLine))),
            ("girls", FormData.List(learners.Where(l => l.Sex == Sex.Female).Select(HealthLine))),
            ("summary", FormData.Blank),
            ("assessedOn", FormData.Date(MeasuredOn)),
            ("assessedBy", FormData.Blank),
            ("certifiedBy", FormData.Blank),
            ("reviewedBy", FormData.Blank));
        return new FormValues(data,
        [
            "Heights, weights and the date they were taken are made up. BMI is the weight divided by the height squared, to two decimals.",
            .. NoLrn(learners),
            .. learners.Where(l => !Measured.ContainsKey(l.Id)).Select(l => $"{PersonNames.Display(l)} has no height and weight yet, so those boxes are empty."),
        ]);
    }

    public static FormValues PermanentRecord(DemoState state, Learner chosen) => new(
        FormData.Object(
            ("learner", FormData.Object(
                ("lastName", FormData.Text(chosen.LastName)),
                ("firstName", FormData.Text(chosen.FirstName)),
                ("nameExtension", FormData.Text(chosen.NameExtension)),
                ("middleName", FormData.Text(chosen.MiddleName)),
                ("lrn", FormData.Text(chosen.Lrn)),
                ("birthDate", FormData.Date(chosen.BirthDate)),
                ("sex", FormData.Text(chosen.Sex.ToString())))),
            ("elementary", FormData.Blank),
            ("otherCredential", FormData.Blank),
            ("records", FormData.List(
            [
                FormData.Object(
                    ("school", School(state)),
                    ("gradeLevel", FormData.Number(state.Section.GradeLevel.Value)),
                    ("section", FormData.Text(state.Section.Name)),
                    ("schoolYear", FormData.Text(Year(state))),
                    ("adviser", FormData.Text(state.Section.AdviserName)),
                    ("areas", FormData.Blank),
                    ("otherAreas", FormData.Blank),
                    ("generalAverage", FormData.Blank),
                    ("generalRemarks", FormData.Blank),
                    ("remedial", FormData.Blank)),
            ])),
            ("certificationOnFront", FormData.Blank),
            ("certificationOnBack", FormData.Blank)),
        [.. NoLrn([chosen])]);

    private static FormData HealthLine(Learner learner)
    {
        (decimal Kilos, decimal Metres)? measured = Measured.TryGetValue(learner.Id, out var found) ? found : null;
        decimal? squared = measured?.Metres * measured?.Metres;
        return FormData.Object(
            ("lrn", FormData.Text(learner.Lrn)),
            ("name", FormData.Text(FullName(learner))),
            ("birthDate", FormData.Date(learner.BirthDate)),
            ("age", FormData.Number(measured is null ? null : AgeOn(learner.BirthDate, MeasuredOn))),
            ("weightKg", FormData.Number(measured?.Kilos)),
            ("heightM", FormData.Number(measured?.Metres)),
            ("heightSquared", FormData.Number(squared)),
            ("bmi", FormData.Number(squared is decimal area ? Math.Round(measured!.Value.Kilos / area, 2, MidpointRounding.AwayFromZero) : null)),
            ("bmiCategory", FormData.Blank),
            ("heightForAge", FormData.Blank),
            ("remarks", FormData.Blank));
    }

    private static int AgeOn(DateOnly born, DateOnly day) =>
        day.Year - born.Year - (day < born.AddYears(day.Year - born.Year) ? 1 : 0);

    /// <summary>The form prints three words for the action. An outcome it has no word for is left to a person.</summary>
    private static string? PrintedAction(YearEnd year) => year.Promotion switch
    {
        { IsFinal: true, Outcome: PromotionOutcome.Promoted } => "PROMOTED",
        { IsFinal: true, Outcome: PromotionOutcome.Retained } => "RETAINED",
        _ => null,
    };

    /// <summary>Counts of the actions taken. A count that could still grow is left empty.</summary>
    private static FormData Actions(IReadOnlyList<Learner> learners, IReadOnlyDictionary<string, YearEnd> years)
    {
        if (learners.Any(l => years[l.Id].Promotion is null))
        {
            return FormData.Blank;
        }

        bool everyoneHasAWord = learners.All(l => PrintedAction(years[l.Id]) is not null);
        FormData Count(string word) => FormData.Object(
            ("male", FormData.Number(learners.Count(l => l.Sex == Sex.Male && PrintedAction(years[l.Id]) == word))),
            ("female", FormData.Number(learners.Count(l => l.Sex == Sex.Female && PrintedAction(years[l.Id]) == word))),
            ("total", FormData.Number(learners.Count(l => PrintedAction(years[l.Id]) == word))));
        return FormData.Object(
            ("promoted", Count("PROMOTED")),
            ("conditional", everyoneHasAWord ? Count("CONDITIONAL") : FormData.Blank),
            ("retained", Count("RETAINED")),
            ("didNotMeetExpectations", FormData.Blank),
            ("fairlySatisfactory", FormData.Blank),
            ("satisfactory", FormData.Blank),
            ("verySatisfactory", FormData.Blank),
            ("outstanding", FormData.Blank),
            ("total", FormData.Blank));
    }

    private static IEnumerable<string> AboutTheYear(IReadOnlyList<Learner> learners, IReadOnlyDictionary<string, YearEnd> years)
    {
        int waiting = learners.Count(l => years[l.Id].Promotion is null);
        if (waiting > 0)
        {
            yield return $"{waiting.ToString(CultureInfo.InvariantCulture)} of {learners.Count} learners have no final grades yet, so the actions are not counted. The Report card page can fill the whole year with made-up scores.";
        }

        foreach (Learner learner in learners.Where(l => years[l.Id].Promotion is not null && PrintedAction(years[l.Id]) is null))
        {
            yield return $"{PersonNames.Display(learner)}: {Grades.Words(years[learner.Id].Promotion!)} The form prints no word for this, so the action is left empty and is in no count.";
        }
    }

    internal static IEnumerable<string> NoLrn(IEnumerable<Learner> learners) =>
        learners.Where(l => l.Lrn is null).Select(l => $"{PersonNames.Display(l)} has no LRN yet, so that box is empty.");

    private static Learner[] Listed(DemoState state) => [.. ClassSheets.ClassList(state).Select(x => x.Learner)];

    /// <summary>The forms ask for the whole middle name, not an initial.</summary>
    internal static string FullName(Learner learner) =>
        $"{learner.LastName}, {string.Join(' ', new[] { learner.FirstName, learner.NameExtension, learner.MiddleName }.Where(part => part is not null))}";

    internal static FormObject School(DemoState state) => FormData.Object(
        ("name", FormData.Text(state.School.Name)),
        ("id", FormData.Blank),
        ("region", FormData.Text(state.School.Region)),
        ("division", FormData.Text(state.School.Division)),
        ("district", FormData.Text(state.School.District)));

    internal static string Year(DemoState state) => $"{state.Section.SchoolYear.StartYear}-{state.Section.SchoolYear.StartYear + 1}";
}
