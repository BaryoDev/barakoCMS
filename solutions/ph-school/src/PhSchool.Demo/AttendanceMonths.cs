using System.Globalization;
using PhSchool.Rules;
using PhSchool.Rules.Forms.Attendance;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>The finished class days of a month, and who is on the register.</summary>
internal sealed record CountedMonth(
    DateOnly First, IReadOnlyList<ClassDay> Days, IReadOnlyList<(Learner Learner, DateOnly FirstDay)> Register, IReadOnlyList<RegisteredLearner> Registered, AttendanceResult Result)
{
    public MonthlyAttendance Attendance => Result.Month ?? throw new InvalidOperationException(string.Join(' ', Result.Problems));
}

/// <summary>Counts a month with the attendance rules.</summary>
internal static class AttendanceMonths
{
    private static readonly AttendancePolicy Policy = new(0.5m, new RuleSource("Half days are not used on this page", null, null, RuleStatus.Assumption));

    public static MonthView View(DemoState state, string month)
    {
        (DateOnly first, IReadOnlyList<ClassDay> days, _, _, AttendanceResult result) = Count(state, month);
        MonthlyAttendance? counted = result.Month;
        return new MonthView(
            Say.Month(first),
            days.Count,
            state.Days.Count(d => SameMonth(d.Date, first) && d.NoClassReason is null) - days.Count,
            counted?.Average is { } average ? average.Combined.ToString("0.##", CultureInfo.InvariantCulture) : null,
            counted?.RegisteredAtEndOfMonth.Total ?? 0,
            [.. (counted?.Learners ?? []).Select(l => new MonthRow(l.LearnerId, l.DaysAbsent, l.DaysTardy, l.DaysPresent, l.DaysRegistered))],
            result.Problems);
    }

    /// <summary>The finished class days of one learner from one day to another, or null when there are none.</summary>
    public static (int ClassDays, int Absent, int Late)? Between(DemoState state, string learnerId, DateOnly first, DateOnly last)
    {
        List<(Learner Learner, DateOnly FirstDay)> register = Register(state);
        DateOnly from = register.First(x => x.Learner.Id == learnerId).FirstDay;
        List<ClassDay> days = [.. state.Days.Where(d => d.Date >= first && d.Date <= last && d.Date >= from && IsFinished(d, register))];
        return days.Count == 0
            ? null
            : (days.Count, days.Count(d => d.Marks[learnerId] == Mark.Absent), days.Count(d => d.Marks[learnerId] == Mark.Late));
    }

    public static List<(Learner Learner, DateOnly FirstDay)> Register(DemoState state) =>
        [.. ClassSheets.ClassList(state).Select(x => (x.Learner, ClassSheets.FirstDay(state, x.Enrolment)))];

    public static CountedMonth Count(DemoState state, string month)
    {
        DateOnly first = DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        List<(Learner Learner, DateOnly FirstDay)> register = Register(state);
        List<ClassDay> days = [.. state.Days.Where(d => SameMonth(d.Date, first) && IsFinished(d, register))];
        List<RegisteredLearner> registered = [.. register.Select(x => new RegisteredLearner(x.Learner.Id, x.Learner.Sex, x.FirstDay, null, Entries(days, x.Learner.Id)))];
        AttendanceResult result = AttendanceRegister.Compute(
            first.Year,
            first.Month,
            [.. days.Select(d => d.Date)],
            registered,
            Policy);
        return new CountedMonth(first, days, register, registered, result);
    }

    /// <summary>A day without a mark counts as present, so a day still being marked must stay out of the count.</summary>
    private static bool IsFinished(ClassDay day, List<(Learner Learner, DateOnly FirstDay)> register) =>
        day.NoClassReason is null && register.All(x => x.FirstDay > day.Date || day.Marks.ContainsKey(x.Learner.Id));

    private static List<AttendanceEntry> Entries(List<ClassDay> days, string learnerId) =>
    [
        .. days.Where(d => d.Marks.TryGetValue(learnerId, out Mark mark) && mark != Mark.Present)
            .Select(d => new AttendanceEntry(d.Date, d.Marks[learnerId] == Mark.Absent ? AttendanceMark.Absent : AttendanceMark.Tardy)),
    ];

    private static bool SameMonth(DateOnly date, DateOnly first) => date.Year == first.Year && date.Month == first.Month;
}
