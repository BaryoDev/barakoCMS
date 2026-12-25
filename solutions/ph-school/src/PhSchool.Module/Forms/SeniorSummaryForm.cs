using barakoCMS.Models;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>The values of the report of senior high school at the end of a year, SF6-SHS.</summary>
internal static class SeniorSummaryForm
{
    private static readonly (int Grade, string Part)[] Grades = [(11, "grade11"), (12, "grade12")];

    /// <summary>What <see cref="Of"/> gives, also as an empty value. A map that asks for anything else cannot be filled yet.</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(
        [
            "school", "semester", "schoolYear", "schoolHead", "totals", "grade11", "grade12",
            .. new[] { "track", "semester", "schoolYear" }.SelectMany(c => new[] { $"grade11/{c}", $"grade12/{c}" }),
        ],
        StringComparer.Ordinal);

    /// <param name="profile">The school profile, or null.</param>
    /// <param name="year">The school year.</param>
    /// <param name="members">Who is enrolled or finished in Grades 11 and 12, or null when the caller may not read grades.</param>
    public static FormContent Of(Content? profile, SchoolYear year, IReadOnlyList<YearMember>? members)
    {
        var school = SchoolHeading.Read(profile);
        var values = Object(
        [
            ("school", SchoolHeading.Of(school)),
            ("semester", Blank),
            ("schoolYear", Text(year.ToString())),
            ("schoolHead", SchoolHeading.Head(school)),
            .. Grades.Select(g => (g.Part, members is null ? Blank : Tracks([.. members.Where(m => m.GradeLevel == g.Grade)]))),
            ("totals", Object([.. Grades.Select(g => (g.Part, Line(members?.Where(m => m.GradeLevel == g.Grade)))), ("all", Line(members))])),
        ]);
        return new FormContent(
            values,
            members is null ? [] : [SeniorStatus.Meaning("totals"), .. YearGrades.Undecided("totals", members.Select(m => m.Year))],
            [.. SchoolHeading.WhyBlank("school", school), new("semester", SeniorStatus.NoSemester), .. WhyBlank(members is not null)]);
    }

    private static IEnumerable<FormNote> WhyBlank(bool read) =>
    [
        .. new[] { "grade11", "grade12", "totals.grade11", "totals.grade12", "totals.all" }
            .SelectMany(p => new FormNote[] { new($"{p}.semester", SeniorStatus.NoSemester), new($"{p}.schoolYear", SeniorStatus.WhyNoCounts(read)) }),
        .. Grades.Select(g => new FormNote($"{g.Part}.track", "These learners are in sections that name no track and strand yet. Enter it in School set-up, under Sections.")),
    ];

    /// <summary>One line for each track and strand, and last the learners of sections that name none.</summary>
    private static FormData Tracks(IReadOnlyList<YearMember> members) => List(members
        .GroupBy(m => m.TrackStrand ?? string.Empty, StringComparer.OrdinalIgnoreCase)
        .OrderBy(t => t.Key.Length == 0)
        .ThenBy(t => t.Key, StringComparer.OrdinalIgnoreCase)
        .Select(t => Object(("track", Text(t.Key)), ("semester", Blank), ("schoolYear", Counts([.. t])))));

    private static FormData Line(IEnumerable<YearMember>? members) => Object(("semester", Blank), ("schoolYear", members is null ? Blank : Counts([.. members])));

    private static FormData Counts(IReadOnlyList<YearMember> members) => SeniorStatus.Counts(StatusOf(members, true), StatusOf(members, false));

    private static IReadOnlyList<bool?> StatusOf(IReadOnlyList<YearMember> members, bool boys) =>
        [.. members.Where(m => m.IsBoy == boys).Select(m => SeniorStatus.IsRegular(m.Year))];
}
