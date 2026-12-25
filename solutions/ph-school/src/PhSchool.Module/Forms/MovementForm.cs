using System.Globalization;
using barakoCMS.Models;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Attendance;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>A section with who was in it over the year and what was counted in one month.</summary>
internal sealed record SectionMonth(Section Section, IReadOnlyList<MonthStay> Stays, MonthCount Month);

/// <summary>The values of the report on movement and attendance of a whole school in one month, SF4.</summary>
internal static class MovementForm
{
    private const string NoTrack = "The counts are not divided by track and strand here. The totals of each grade level are filled in.";

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(
        [
            "school", "schoolYear", "month", "schoolHead", "sections", "gradeLevels", "totals", "semester", "grade11", "grade12",
            "sections/section", "sections/adviser", "grade11/track", "grade11/strand", "grade12/track", "grade12/strand",
            .. new[] { "gradeLevel", "registered", "attendance", "droppedOut", "transferredOut", "transferredIn", "mortality", "shiftedIn", "shiftedOut" }
                .SelectMany(c => new[] { $"sections/{c}", $"gradeLevels/{c}", $"grade11/{c}", $"grade12/{c}" }),
        ],
        StringComparer.Ordinal);

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="year">The school year.</param>
    /// <param name="month">The first day of the month.</param>
    /// <param name="grades">The grade levels the form is for.</param>
    /// <param name="sections">Every section of those grade levels.</param>
    public static FormContent Of(Content? profile, SchoolYear year, DateOnly month, (int From, int To) grades, IReadOnlyList<SectionMonth> sections)
    {
        var school = SchoolHeading.Read(profile);
        var listed = sections.OrderBy(s => s.Section.GradeLevel.Value).ThenBy(s => s.Section.Name, StringComparer.OrdinalIgnoreCase).ToList();
        // The official form is for senior high school and has no line for a section. What it has no box for would be told as a problem.
        var senior = grades.From > 10;
        IReadOnlyList<SectionMonth> In(int grade) => [.. listed.Where(s => s.Section.GradeLevel.Value == grade)];
        var values = Object(
            ("school", SchoolHeading.Of(school)),
            ("schoolYear", Text(year.ToString())),
            ("month", Text(month.ToString("MMMM yyyy", CultureInfo.InvariantCulture))),
            ("schoolHead", SchoolHeading.Head(school)),
            ("semester", Blank), ("grade11", Blank), ("grade12", Blank),
            ("sections", senior ? Blank : List(listed.Select(s => Object(
            [
                ("gradeLevel", Text(s.Section.GradeLevel.ToString())), ("section", Text(s.Section.Name)), ("adviser", Text(s.Section.AdviserName)), .. Movement([s], month),
            ])))),
            ("gradeLevels", senior ? Blank : List(Enumerable.Range(grades.From, grades.To - grades.From + 1).Select(g => Object(
                [("gradeLevel", Text(new GradeLevel(g).ToString())), .. Movement(In(g), month)])))),
            ("totals", Object([("all", Object([.. Movement(listed, month)])), .. senior ? new[] { 11, 12 }.Select(g => ($"grade{g}", (FormData)Object([.. Movement(In(g), month)]))) : []])));
        return new FormContent(values, [.. Notes(listed)], [.. SchoolHeading.WhyBlank("school", school), .. WhyBlank]);
    }

    private static IEnumerable<(string, FormData)> Movement(IReadOnlyList<SectionMonth> sections, DateOnly month)
    {
        BySex<int> registered = new(sections.Sum(s => s.Month.Register.RegisteredAtEndOfMonth.Male), sections.Sum(s => s.Month.Register.RegisteredAtEndOfMonth.Female));
        // Sections can have a different number of school days, so the averages of the sections are added and not the days.
        var averages = sections.Where(s => s.Month.Rows.Count > 0).Select(s => s.Month.Register.Average).ToList();
        var known = averages.Count > 0 && averages.TrueForAll(a => a is not null);
        decimal? Average(Func<AverageDailyAttendance, decimal> of) => known ? averages.Sum(a => of(a!)) : null;
        var (male, female, all) = (Average(a => a.Male), Average(a => a.Female), Average(a => a.Combined));
        yield return ("registered", MonthForm.BySexOf(registered.Male, registered.Female));
        yield return ("attendance", Object(
            ("dailyAverage", Object(("male", MonthForm.Two(male)), ("female", MonthForm.Two(female)), ("total", MonthForm.Two(all)))),
            ("percent", Object(
                ("male", MonthForm.Two(MonthForm.Percent(male, registered.Male))),
                ("female", MonthForm.Two(MonthForm.Percent(female, registered.Female))),
                ("total", MonthForm.Two(MonthForm.Percent(all, registered.Total)))))));
        yield return ("droppedOut", Gone(sections, EnrolmentStatus.Dropped, month));
        yield return ("transferredOut", Gone(sections, EnrolmentStatus.TransferredOut, month));
        yield return ("transferredIn", Blank);
        yield return ("mortality", Blank);
        yield return ("shiftedIn", Blank);
        yield return ("shiftedOut", Blank);
    }

    private static FormData Gone(IReadOnlyList<SectionMonth> sections, EnrolmentStatus how, DateOnly month)
    {
        var last = sections.SelectMany(s => s.Stays).Where(s => !s.ToAnother && s.Member.Enrolment.Status == how && s.Last is not null)
            .Select(s => (s.Member.Learner.Sex, Day: s.Last!.Value)).ToList();
        FormData Count(Func<DateOnly, bool> when) => MonthForm.BySexOf(last.Count(l => l.Sex == Sex.Male && when(l.Day)), last.Count(l => l.Sex == Sex.Female && when(l.Day)));
        return Object(("before", Count(d => d < month)), ("month", Count(d => d >= month && d < month.AddMonths(1))), ("toDate", Count(d => d < month.AddMonths(1))));
    }

    private static IEnumerable<FormNote> Notes(IReadOnlyList<SectionMonth> sections)
    {
        yield return new("totals", "The averages are those of the attendance report of each section, added up, and are rounded to two decimals.");
        yield return new("grade11", NoTrack);
        if (sections.Any(s => s.Month.Rows.Count > 0 && s.Month.Register.Average is null))
        {
            yield return new("totals", "A section without attendance in the month leaves its grade level and the whole school without an average.");
        }
    }

    private static IEnumerable<FormNote> WhyBlank
    {
        get
        {
            yield return new("sections.adviser", "These sections name no adviser.");
            yield return new("semester", "The school keeps terms, and semesters are not kept here.");
            yield return new("grade11", NoTrack);
            yield return new("grade12", NoTrack);
            foreach (var part in new[] { "sections", "gradeLevels", "totals.all", "totals.grade11", "totals.grade12" })
            {
                yield return new($"{part}.attendance", "There was no school day in the month, or nobody was registered at its end.");
                yield return new($"{part}.transferredIn", "The form does not say whether it counts those who came before classes began.");
                yield return new($"{part}.mortality", "The death of a learner is not kept here as such.");
                yield return new($"{part}.shiftedIn", "Moves from one track or strand to another are not counted here.");
                yield return new($"{part}.shiftedOut", "Moves from one track or strand to another are not counted here.");
            }
        }
    }
}
