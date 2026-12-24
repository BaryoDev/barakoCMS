using System.Globalization;
using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Attendance;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The time one learner was in the section, from the first day to the last, or with no last day while they are there.</summary>
internal sealed record MonthStay(SectionMember Member, DateOnly First, DateOnly? Last, bool TransferredIn, bool FromAnother, bool ToAnother);

/// <summary>The values of the attendance report of one section for one month, SF2 for senior high school.</summary>
internal static class MonthForm
{
    private const int Columns = 30;

    private const string NoTrack = "The track, strand and course are not kept here.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        "school", "semester", "schoolYear", "gradeLevel", "trackStrand", "section", "course", "month", "schoolDays", "dates", "boys", "girls", "daily", "totals",
        "summary", "adviser", "schoolHead",
        "boys/name", "boys/days", "boys/absent", "boys/tardy", "boys/remarks", "girls/name", "girls/days", "girls/absent", "girls/tardy", "girls/remarks",
    };

    // The register asks for it, and no half day is ever recorded here.
    private static readonly AttendancePolicy Policy = new(1, new RuleSource("Not used, because no half day is recorded here", null, null, RuleStatus.Assumption));

    /// <summary>One learner on the form. Somebody who left and came back is one row with two stays.</summary>
    private sealed record Row(IReadOnlyList<MonthStay> Stays, RegisteredLearner Register, IReadOnlyDictionary<DateOnly, string> Marks, int NotCounted, string? Remark);

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="section">The section.</param>
    /// <param name="month">The first day of the month.</param>
    /// <param name="stays">When each learner was in the section, also of those who are in another one now.</param>
    /// <param name="attendance">The attendance entries of the section in that month.</param>
    public static FormContent Of(Content? profile, Section section, DateOnly month, IReadOnlyList<MonthStay> stays, IReadOnlyList<Content> attendance)
    {
        var school = SchoolHeading.Read(profile);
        var marks = attendance.Select(a => new EntryReader(a, SchoolTypes.AttendanceDay)).ToLookup(a => a.RequiredReference("Enrolment").ToString());
        DateOnly[] days = [.. marks.SelectMany(m => m).Select(a => a.RequiredDate("Day")).Distinct().Order()];
        var rows = stays
            .Where(s => s.First < month.AddMonths(1) && (s.Last is not { } until || until >= month))
            .GroupBy(s => s.Member.Learner.Id)
            .Select(g => ToRow([.. g.OrderBy(s => s.First)], marks))
            .Select(r => r with { Remark = Remark(r.Stays[^1], days.Length > 0 ? days[0] : month, month) })
            .ToList();
        var counted = AttendanceRegister.Compute(month.Year, month.Month, days, [.. rows.Select(r => r.Register)], Policy);
        if (counted.Month is not { } register)
        {
            throw new UnreadableRecordException($"The attendance of this month contradicts the enrolments. {string.Join(" ", counted.Problems.Take(5))}");
        }

        var calendar = Calendar(month, days);
        var unmarked = register.Learners.Sum(l => l.DaysRegistered) - rows.Sum(r => r.Marks.Count);
        return new FormContent(
            Values(school, section, month, rows, register, calendar),
            [.. Notes(rows, register, unmarked, days.Count(d => !calendar.Contains(d)))],
            [.. SchoolHeading.WhyBlank("school", school), .. WhyBlank]);
    }

    private static FormData Values(
        EntryReader? school, Section section, DateOnly month, IReadOnlyList<Row> rows, MonthlyAttendance register, DateOnly[] calendar)
    {
        var (boys, girls) = SectionRoll.BySex(rows.Select(r => r.Stays[0].Member));
        FormData ToCells(SectionMember m) => Cells(rows.Single(r => r.Stays[0].Member == m), register, calendar);
        return Object(
            ("school", SchoolHeading.Of(school)),
            ("semester", Blank),
            ("schoolYear", Text(section.SchoolYear.ToString())),
            ("gradeLevel", Text(section.GradeLevel.Value.ToString(CultureInfo.InvariantCulture))),
            ("trackStrand", Blank),
            ("section", Text(section.Name)),
            ("course", Blank),
            ("month", Text(month.ToString("MMMM yyyy", CultureInfo.InvariantCulture))),
            ("schoolDays", Number(register.SchoolDays)),
            ("dates", List(calendar.Select(d => d.Month == month.Month ? Number(d.Day) : Blank))),
            ("boys", List(boys.Select(ToCells))),
            ("girls", List(girls.Select(ToCells))),
            ("daily", List(calendar.Select(d => register.Days.FirstOrDefault(r => r.Date == d) is { } day ? BySexOf(day.Attendance.Male, day.Attendance.Female) : Blank))),
            ("totals", Object(("absent", Sum(register, l => l.DaysAbsent)), ("tardy", Sum(register, l => l.DaysTardy)))),
            ("summary", Summary(register, rows, month)),
            ("adviser", Text(section.AdviserName)),
            ("schoolHead", SchoolHeading.Head(school)));
    }

    private static Row ToRow(IReadOnlyList<MonthStay> stays, ILookup<string, EntryReader> attendance)
    {
        var all = stays.Select(s => s.Member.Enrolment.Id).Distinct().SelectMany(id => attendance[id]).ToDictionary(a => a.RequiredDate("Day"), a => a.RequiredText("Mark"));
        // The day of a move is often written down after the adviser marked that day. Any other mark outside the stays is a contradiction and is refused.
        var moved = stays.Any(s => s.FromAnother || s.ToAnother);
        var marks = all.Where(m => !moved || stays.Any(s => new RegisterStay(s.First, s.Last).Includes(m.Key))).ToDictionary();
        var entries = marks.Where(m => m.Value != "present").Select(m => new AttendanceEntry(m.Key, m.Value == "absent" ? AttendanceMark.Absent : AttendanceMark.Tardy));
        return new Row(
            stays,
            new RegisteredLearner(stays[0].Member.Learner.Id, stays[0].Member.Learner.Sex, [.. stays.Select(s => new RegisterStay(s.First, s.Last))], [.. entries]),
            marks,
            all.Count - marks.Count,
            null);
    }

    /// <summary>
    /// The day of each column. The blank has five weeks from Monday to Saturday, and they start with the week
    /// of the first school day, or of the first of the month when there was none.
    /// </summary>
    private static DateOnly[] Calendar(DateOnly month, DateOnly[] days)
    {
        var first = days.Length > 0 ? days[0] : month;
        var monday = first.AddDays(-(((int)first.DayOfWeek + 6) % 7));
        return [.. Enumerable.Range(0, Columns).Select(i => monday.AddDays((i / 6 * 7) + (i % 6)))];
    }

    private static FormData Cells(Row row, MonthlyAttendance register, DateOnly[] calendar)
    {
        var counted = register.Learners.Single(l => l.LearnerId == row.Register.LearnerId);
        return Object(
            ("name", Text(SchoolHeading.FullName(row.Stays[0].Member.Learner))),
            ("days", List(calendar.Select(d => register.Days.Any(r => r.Date == d) && AttendanceCodes.For(row.Register, d) is { } code ? Text(code) : Blank))),
            ("absent", Number(counted.DaysAbsent)),
            ("tardy", Number(counted.DaysTardy)),
            ("remarks", Text(row.Remark)));
    }

    /// <summary>Why the row of somebody who came or left within the month has days that are not theirs.</summary>
    private static string? Remark(MonthStay last, DateOnly firstSchoolDay, DateOnly month)
    {
        DateOnly? came = last.First > firstSchoolDay && last.First < month.AddMonths(1) ? last.First : null;
        var left = last.Last is { } on && on >= month && on < month.AddMonths(1) ? last.Last : null;
        var how = last.FromAnother ? "Moved from another section, first" : last.TransferredIn ? "Transferred in, first" : "First";
        var gone = last.ToAnother ? "Moved to another section" : last.Member.Enrolment.Status == EnrolmentStatus.TransferredOut ? "Transferred out" : "No longer in school";
        return (came, left) switch
        {
            (null, null) => null,
            ({ } first, null) => $"{how} day {first:yyyy-MM-dd}",
            (null, { } final) => $"{gone}, last day {final:yyyy-MM-dd}",
            ({ } first, { } final) => $"First day {first:yyyy-MM-dd}, last day {final:yyyy-MM-dd}",
        };
    }

    /// <summary>What the blank prints a formula for, and what is counted from the enrolments.</summary>
    private static FormData Summary(MonthlyAttendance register, IReadOnlyList<Row> rows, DateOnly month)
    {
        var (end, average) = (register.RegisteredAtEndOfMonth, register.Average);
        FormData Left(EnrolmentStatus how)
        {
            int Of(Sex sex) => rows.Where(r => r.Register.Sex == sex).SelectMany(r => r.Stays)
                .Count(s => !s.ToAnother && s.Member.Enrolment.Status == how && s.Last is { } on && on >= month && on < month.AddMonths(1));
            return BySexOf(Of(Sex.Male), Of(Sex.Female));
        }

        static FormData Two(decimal? value) => Number(value is { } v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null);
        static decimal? Percent(decimal? of, int all) => all == 0 ? null : of * 100 / all;
        return Object(
            ("enrolment", Blank), ("lateEnrolment", Blank),
            ("registered", BySexOf(end.Male, end.Female)),
            ("percentOfEnrolment", Blank),
            ("averageDailyAttendance", Object(("male", Two(average?.Male)), ("female", Two(average?.Female)), ("total", Two(average?.Combined)))),
            ("percentOfAttendance", Object(
                ("male", Two(Percent(average?.Male, end.Male))), ("female", Two(Percent(average?.Female, end.Female))), ("total", Two(Percent(average?.Combined, end.Total))))),
            ("absentFiveDays", Blank),
            ("noLongerInSchool", Left(EnrolmentStatus.Dropped)), ("transferredOut", Left(EnrolmentStatus.TransferredOut)),
            ("transferredIn", Blank), ("shiftedOut", Blank), ("shiftedIn", Blank));
    }

    private static FormData Sum(MonthlyAttendance register, Func<LearnerAttendance, int> days)
    {
        int Of(Sex sex) => register.Learners.Where(l => l.Sex == sex).Sum(days);
        return BySexOf(Of(Sex.Male), Of(Sex.Female));
    }

    private static FormData BySexOf(decimal male, decimal female) => Object(("male", Number(male)), ("female", Number(female)), ("total", Number(male + female)));

    private static IEnumerable<FormNote> Notes(IReadOnlyList<Row> rows, MonthlyAttendance register, int unmarked, int daysWithoutColumn)
    {
        yield return new("summary", "The averages and percentages follow the formulas printed on the blank and are rounded to two decimals. The blank prints no rule for the rounding.");
        if (register.Learners.Sum(l => l.DaysTardy) > 0)
        {
            yield return new("boys", "Tardy days are counted and not drawn. Shade half of the cell by hand.");
        }

        if (unmarked > 0)
        {
            yield return new("boys", $"{unmarked} mark(s) are missing on days when attendance was taken. They count as present.");
        }

        if (daysWithoutColumn > 0)
        {
            yield return new("dates", $"{daysWithoutColumn} school day(s) have no column on the blank. They are in the totals.");
        }

        if (rows.Any(r => r.Stays.Any(s => s.FromAnother || s.ToAnother)))
        {
            yield return new("boys", "A learner who moved to another section of the school is listed in both, with the days in each. The count of the end of the month has them only where they are then.");
        }

        if (rows.Sum(r => r.NotCounted) is > 0 and var notCounted)
        {
            yield return new("boys", $"{notCounted} mark(s) were made here on a day the learner was in another section. They are not counted. Look at the day of the move.");
        }

        if (rows.Any(r => r.Remark is not null))
        {
            yield return new("boys", "For a learner who came from or went to another school the form asks for the name of that school, and for one who left, the number of the reason. An enrolment holds neither, so write them by hand.");
        }
    }

    private static readonly FormNote[] WhyBlank =
    [
        SectionRoll.NoAdviser,
        new("semester", "The school keeps terms, and which semester a month belongs to is not kept here."),
        new("trackStrand", NoTrack),
        new("course", NoTrack),
        new("dates", "These days are in another month."),
        new("daily", "No attendance was taken on these days."),
        .. SectionRoll.Each("days", "Blank is how the form marks a learner who is present. N marks a day on which the learner was not in the section. The form has no mark for that, so N is ours."),
        .. SectionRoll.Each("remarks", "These learners neither came nor left within the month."),
        new("summary.enrolment", "It counts the first Friday of the semester, and semesters are not kept here."),
        new("summary.lateEnrolment", "The cut-off for late enrolment is not kept here."),
        new("summary.percentOfEnrolment", "It needs the enrolment on the first Friday of the semester."),
        new("summary.averageDailyAttendance", "There was no school day to divide by."),
        new("summary.percentOfAttendance", "There was no school day, or nobody was registered at the end of the month."),
        new("summary.absentFiveDays", "The blank does not say whether days of the month before count."),
        new("summary.transferredIn", "The blank does not say whether it counts those who came before classes began."),
        new("summary.shiftedOut", NoTrack),
        new("summary.shiftedIn", NoTrack),
    ];
}
