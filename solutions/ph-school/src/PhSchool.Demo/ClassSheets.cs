using System.Globalization;
using PhSchool.Rules;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>The class list, attendance days and raw scores.</summary>
internal static class ClassSheets
{
    public static ClassSheet Build(DemoState state)
    {
        List<(ClassRow Row, AccountBalance Balance)> rows =
        [
            .. ClassList(state).Select(x => Row(state, x.Learner, x.Enrolment)),
        ];
        AccountBalance total = rows.Aggregate(default(AccountBalance), (sum, r) => sum + r.Balance);
        ClassDay? today = state.Days.FirstOrDefault(d => d.Date == state.Today);
        return new ClassSheet(
            [.. rows.Select(r => r.Row)],
            total.Family.ToString(),
            total.Subsidy.ToString(),
            rows.Count(r => r.Row.Overdue is not null),
            today is null || today.NoClassReason is not null || rows.All(r => today.Marks.ContainsKey(r.Row.LearnerId)),
            [
                .. state.Enrolments.Where(e => e.Status == EnrolmentStatus.Applied)
                    .Select(e => new Applicant(e.LearnerId, PersonNames.Display(state.Learners.First(l => l.Id == e.LearnerId)))),
            ]);
    }

    public static IEnumerable<(Learner Learner, Enrolment Enrolment)> ClassList(DemoState state) =>
        state.Enrolments.Where(e => e.Status == EnrolmentStatus.Enrolled && e.SectionId == state.Section.Id)
            .Select(e => (Learner: state.Learners.First(l => l.Id == e.LearnerId), Enrolment: e))
            .OrderBy(x => x.Learner.Sex)
            .ThenBy(x => PersonNames.Display(x.Learner), StringComparer.OrdinalIgnoreCase);

    /// <summary>Someone who enrolled before classes opened is on the register from the first day of class.</summary>
    public static DateOnly FirstDay(DemoState state, Enrolment enrolment) =>
        enrolment.EnrolledOn!.Value > state.Days[0].Date ? enrolment.EnrolledOn.Value : state.Days[0].Date;

    /// <summary>Moves the practice date and opens an attendance day for each weekday passed.</summary>
    public static Change MoveToday(DemoState state, string date)
    {
        DateOnly last = state.Policy.Enrolment.Dates!.LastDay;
        if (!Say.TryDate(date, out DateOnly today) || today < state.Today || today > last)
        {
            return Change.Refused(new FieldError("today", $"Choose a day from {Say.Day(state.Today)} to {Say.Day(last)}. To go back, press Undo."));
        }

        List<ClassDay> days = [.. state.Days];
        for (DateOnly day = days[^1].Date.AddDays(1); day <= today; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days.Add(new ClassDay(day, new Dictionary<string, Mark>()));
            }
        }

        return Change.Done(state with { Today = today, Days = days }, $"The practice date is now {Say.Day(today)}.");
    }

    public static ScoreCheck CheckScore(string text, string highestText)
    {
        string value = text.Trim();
        decimal highest = decimal.Parse(highestText, CultureInfo.InvariantCulture);
        if (value.Length == 0)
        {
            return new ScoreCheck(true, null, null);
        }

        if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal score))
        {
            return new ScoreCheck(false, null, "Type a number, or leave it blank if there is no score yet.");
        }

        return score > highest
            ? new ScoreCheck(false, null, $"The highest possible score is {highest.ToString("0.##", CultureInfo.InvariantCulture)}.")
            : new ScoreCheck(true, score, null);
    }

    private static (ClassRow Row, AccountBalance Balance) Row(DemoState state, Learner learner, Enrolment enrolment)
    {
        StatementOfAccount account = Accounts.Statement(state, learner.Id);
        Mark[] marks = [.. state.Days.Where(d => d.Marks.ContainsKey(learner.Id)).Select(d => d.Marks[learner.Id])];
        ClassRow row = new(
            learner.Id,
            PersonNames.Display(learner),
            learner.Lrn,
            learner.Sex,
            FirstDay(state, enrolment),
            account.Closing.Family.ToString(),
            account.Closing.Subsidy.ToString(),
            account.Overdue > Centavos.Zero ? account.Overdue.ToString() : null,
            marks.Count(m => m == Mark.Absent),
            marks.Count(m => m == Mark.Late),
            state.Records.Sum(r => Enumerable.Range(0, r.Items.Count).Count(i => IsGiven(r, i) && !HasScore(r, learner.Id, i))),
            EnrolmentDesk.ToFollow(state, enrolment));
        return (row, account.Closing);
    }

    private static bool IsGiven(ClassRecord record, int item) => record.Scores.Values.Any(s => s[item] is not null);

    private static bool HasScore(ClassRecord record, string learnerId, int item) =>
        record.Scores.TryGetValue(learnerId, out decimal?[]? scores) && scores[item] is not null;
}
