#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Numerics;
using PhSchool.Rules.Model;

namespace PhSchool.Rules.Forms.Attendance;

public enum AttendanceMark
{
    Absent,

    /// <summary>Present for half of the school day.</summary>
    HalfDay,

    /// <summary>Present, but came late or left early.</summary>
    Tardy,
}

/// <summary>A mark for one school day. A day without a mark is a day present.</summary>
public sealed record AttendanceEntry(DateOnly Date, AttendanceMark Mark);

/// <summary>
/// One unbroken time on the register, both days counted. They mean what <c>EnrolledOn</c> and
/// <c>LeftOn</c> mean on an <see cref="Enrolment"/>. <c>LastDay</c> is null while the learner is still there.
/// </summary>
public sealed record RegisterStay(DateOnly FirstDay, DateOnly? LastDay)
{
    public bool Includes(DateOnly day) => FirstDay <= day && (LastDay is null || day <= LastDay);
}

/// <param name="Stays">One for most learners, and one more for each time a learner came back.</param>
/// <param name="Entries">The marks of the month, whichever stay they fall in.</param>
public sealed record RegisteredLearner(
    string LearnerId,
    Sex Sex,
    IReadOnlyList<RegisterStay> Stays,
    IReadOnlyList<AttendanceEntry> Entries)
{
    public RegisteredLearner(string learnerId, Sex sex, DateOnly firstDay, DateOnly? lastDay, IReadOnlyList<AttendanceEntry> entries)
        : this(learnerId, sex, [new RegisterStay(firstDay, lastDay)], entries)
    {
    }

    public bool IsOnRegister(DateOnly day) => Stays.Any(stay => stay.Includes(day));
}

/// <summary>What the counting needs and cannot decide by itself.</summary>
/// <param name="HalfDayCountsAs">How much of a day present a half day is, from 0 to 1.</param>
public sealed record AttendancePolicy(decimal HalfDayCountsAs, RuleSource Source);

public readonly record struct BySex<T>(T Male, T Female)
    where T : struct, INumber<T>
{
    public T Total => Male + Female;

    public T this[Sex sex] => sex == Sex.Male ? Male : Female;
}

/// <param name="Attendance">Days present on this day, with a half day counted as the policy says.</param>
public sealed record DayAttendance(
    DateOnly Date,
    BySex<int> Registered,
    BySex<int> Absent,
    BySex<int> HalfDay,
    BySex<int> Tardy,
    BySex<decimal> Attendance);

/// <param name="DaysRegistered">School days of the month the learner was on the register.</param>
public sealed record LearnerAttendance(
    string LearnerId,
    Sex Sex,
    int DaysRegistered,
    int DaysAbsent,
    int HalfDays,
    int DaysTardy,
    decimal DaysPresent);

/// <summary>Attendance divided by school days, not rounded.</summary>
public sealed record AverageDailyAttendance(decimal Male, decimal Female, decimal Combined);

/// <summary>
/// The counts of one month. Percentages are not here, because the formulas for them are official rules
/// that have not been read yet. Every number they could need is.
/// </summary>
/// <param name="RegisteredAtEndOfMonth">Learners on the register on the last calendar day.</param>
/// <param name="Joined">Stays whose first day is in the month, so a learner who came back is counted again.</param>
/// <param name="Left">Stays whose last day is in the month.</param>
/// <param name="TotalAttendance">The attendance of every school day added up.</param>
/// <param name="Average">Null when the month has no school day, since there is nothing to divide by.</param>
public sealed record MonthlyAttendance(
    int Year,
    int Month,
    int SchoolDays,
    IReadOnlyList<DayAttendance> Days,
    IReadOnlyList<LearnerAttendance> Learners,
    BySex<int> RegisteredAtEndOfMonth,
    BySex<int> Joined,
    BySex<int> Left,
    BySex<decimal> TotalAttendance,
    AverageDailyAttendance? Average);

/// <param name="Month">Null when the register contradicts itself, because a total over it would mean nothing.</param>
/// <param name="Problems">What is wrong, with learner ids and dates but no names.</param>
public sealed record AttendanceResult(MonthlyAttendance? Month, IReadOnlyList<string> Problems);

/// <summary>The arithmetic of a daily attendance register, for one section and one month.</summary>
public static class AttendanceRegister
{
    public static AttendanceResult Compute(
        int year,
        int month,
        IReadOnlyList<DateOnly> schoolDays,
        IReadOnlyList<RegisteredLearner> learners,
        AttendancePolicy policy)
    {
        DateOnly monthStart = new(year, month, 1);
        DateOnly monthEnd = monthStart.AddMonths(1).AddDays(-1);
        List<string> problems = Check(monthStart, monthEnd, schoolDays, learners, policy);
        if (problems.Count > 0)
        {
            return new AttendanceResult(null, problems);
        }

        Dictionary<string, Dictionary<DateOnly, AttendanceMark>> marks = learners.ToDictionary(
            learner => learner.LearnerId,
            learner => learner.Entries.ToDictionary(entry => entry.Date, entry => entry.Mark));
        DateOnly[] dates = [.. schoolDays.Order()];
        List<DayAttendance> days = [.. dates.Select(date => CountDay(date, learners, marks, policy))];
        BySex<decimal> total = new(days.Sum(day => day.Attendance.Male), days.Sum(day => day.Attendance.Female));
        MonthlyAttendance counted = new(
            year,
            month,
            days.Count,
            days,
            [.. learners.Select(learner => CountLearner(learner, dates, marks[learner.LearnerId], policy))],
            Count(learners, learner => learner.IsOnRegister(monthEnd)),
            CountStays(learners, stay => stay.FirstDay >= monthStart && stay.FirstDay <= monthEnd),
            CountStays(learners, stay => stay.LastDay >= monthStart && stay.LastDay <= monthEnd),
            total,
            days.Count == 0
                ? null
                : new AverageDailyAttendance(total.Male / days.Count, total.Female / days.Count, total.Total / days.Count));
        return new AttendanceResult(counted, []);
    }

    private static BySex<int> Count(IEnumerable<RegisteredLearner> learners, Func<RegisteredLearner, bool> include)
    {
        int male = 0;
        int female = 0;
        foreach (RegisteredLearner learner in learners.Where(include))
        {
            male += learner.Sex == Sex.Male ? 1 : 0;
            female += learner.Sex == Sex.Female ? 1 : 0;
        }

        return new BySex<int>(male, female);
    }

    private static BySex<int> CountStays(IReadOnlyList<RegisteredLearner> learners, Func<RegisterStay, bool> include)
    {
        int Of(Sex sex) => learners.Where(learner => learner.Sex == sex).Sum(learner => learner.Stays.Count(include));
        return new BySex<int>(Of(Sex.Male), Of(Sex.Female));
    }

    private static DayAttendance CountDay(
        DateOnly date,
        IReadOnlyList<RegisteredLearner> learners,
        Dictionary<string, Dictionary<DateOnly, AttendanceMark>> marks,
        AttendancePolicy policy)
    {
        List<RegisteredLearner> here = [.. learners.Where(learner => learner.IsOnRegister(date))];
        BySex<int> Marked(AttendanceMark mark) => Count(
            here,
            learner => marks[learner.LearnerId].TryGetValue(date, out AttendanceMark given) && given == mark);

        BySex<int> registered = Count(here, _ => true);
        BySex<int> absent = Marked(AttendanceMark.Absent);
        BySex<int> half = Marked(AttendanceMark.HalfDay);
        return new DayAttendance(
            date,
            registered,
            absent,
            half,
            Marked(AttendanceMark.Tardy),
            new BySex<decimal>(
                Present(registered.Male, absent.Male, half.Male, policy),
                Present(registered.Female, absent.Female, half.Female, policy)));
    }

    private static LearnerAttendance CountLearner(
        RegisteredLearner learner,
        DateOnly[] dates,
        Dictionary<DateOnly, AttendanceMark> marks,
        AttendancePolicy policy)
    {
        int registered = dates.Count(learner.IsOnRegister);
        int absent = marks.Values.Count(mark => mark == AttendanceMark.Absent);
        int half = marks.Values.Count(mark => mark == AttendanceMark.HalfDay);
        return new LearnerAttendance(
            learner.LearnerId,
            learner.Sex,
            registered,
            absent,
            half,
            marks.Values.Count(mark => mark == AttendanceMark.Tardy),
            Present(registered, absent, half, policy));
    }

    private static decimal Present(int registered, int absent, int half, AttendancePolicy policy) =>
        registered - absent - (half * (1 - policy.HalfDayCountsAs));

    private static List<string> Check(
        DateOnly monthStart,
        DateOnly monthEnd,
        IReadOnlyList<DateOnly> schoolDays,
        IReadOnlyList<RegisteredLearner> learners,
        AttendancePolicy policy)
    {
        List<string> problems = [];
        if (policy.HalfDayCountsAs is < 0 or > 1)
        {
            problems.Add("A half day counts as 0 to 1 of a day.");
        }

        HashSet<DateOnly> days = [];
        foreach (DateOnly day in schoolDays)
        {
            if (day < monthStart || day > monthEnd)
            {
                problems.Add($"School day {day:O} is not in the month.");
            }

            if (!days.Add(day))
            {
                problems.Add($"School day {day:O} is listed twice.");
            }
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (RegisteredLearner learner in learners)
        {
            if (!ids.Add(learner.LearnerId))
            {
                problems.Add($"Learner {learner.LearnerId} is listed twice. Give every stay of a learner in one entry.");
            }

            CheckLearner(learner, days, problems);
        }

        return problems;
    }

    private static void CheckLearner(RegisteredLearner learner, HashSet<DateOnly> days, List<string> problems)
    {
        if (learner.Stays.Count == 0)
        {
            problems.Add($"Learner {learner.LearnerId} has no days on the register.");
        }

        if (learner.Stays.Any(stay => stay.LastDay < stay.FirstDay))
        {
            problems.Add($"Learner {learner.LearnerId} leaves the register before joining it.");
        }

        RegisterStay[] stays = [.. learner.Stays.OrderBy(stay => stay.FirstDay)];
        if (stays.Zip(stays.Skip(1)).Any(pair => pair.First.Includes(pair.Second.FirstDay)))
        {
            problems.Add($"Learner {learner.LearnerId} joins the register again before leaving it.");
        }

        HashSet<DateOnly> marked = [];
        foreach (AttendanceEntry entry in learner.Entries)
        {
            string what = $"Learner {learner.LearnerId} has a mark on {entry.Date:O}";
            if (!Enum.IsDefined(entry.Mark))
            {
                problems.Add($"{what} that is not known.");
            }

            if (!days.Contains(entry.Date))
            {
                problems.Add($"{what}, which is not a school day of the month.");
            }
            else if (!learner.IsOnRegister(entry.Date))
            {
                problems.Add($"{what}, when the learner is not on the register.");
            }

            if (!marked.Add(entry.Date))
            {
                problems.Add($"{what} twice.");
            }
        }
    }
}
