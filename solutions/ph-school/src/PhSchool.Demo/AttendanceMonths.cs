using System.Globalization;
using PhSchool.Rules;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Attendance;
using PhSchool.Rules.Forms.Workbooks;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>Counts a month with the attendance rules, and draws it as a sheet with the forms engine.</summary>
internal static class AttendanceMonths
{
    private const string LayoutFile = "monthly-attendance.json";
    private static readonly AttendancePolicy Policy = new(0.5m, new RuleSource("Half days are not used on this page", null, null, RuleStatus.Assumption));

    public static MonthView View(DemoState state, string month)
    {
        (DateOnly first, List<ClassDay> days, AttendanceResult result) = Count(state, month);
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

    public static SheetView Sheet(DemoState state, string month)
    {
        DrawnForm drawn = Draw(state, month);
        SheetModel sheet = drawn.Workbook.Sheets[0];
        int columns = sheet.Rows.SelectMany(r => r.Cells).Max(c => c.At.Column);
        return new SheetView(
            drawn.Layout.Title,
            Say.Source(drawn.Layout.Source),
            drawn.Layout.ComparedWithOfficialBlank,
            [.. Enumerable.Range(1, columns).Select(c => sheet.Columns.FirstOrDefault(w => w.From <= c && c <= w.To)?.Width ?? 9)],
            [.. Enumerable.Range(1, sheet.Rows.Max(r => r.Number)).Select(n => Row(sheet, n, columns))],
            [.. drawn.Problems.Select(p => $"{p.Kind} at {p.At}: {p.Path}")]);
    }

    public static string Workbook(DemoState state, string month) => Convert.ToBase64String(XlsxWriter.Write(Draw(state, month).Workbook));

    private static (DateOnly First, List<ClassDay> Days, AttendanceResult Result) Count(DemoState state, string month)
    {
        DateOnly first = DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        List<(Learner Learner, DateOnly FirstDay)> register = [.. ClassSheets.ClassList(state).Select(x => (x.Learner, ClassSheets.FirstDay(state, x.Enrolment)))];
        List<ClassDay> days = [.. state.Days.Where(d => SameMonth(d.Date, first) && IsFinished(d, register))];
        AttendanceResult result = AttendanceRegister.Compute(
            first.Year,
            first.Month,
            [.. days.Select(d => d.Date)],
            [.. register.Select(x => new RegisteredLearner(x.Learner.Id, x.Learner.Sex, x.FirstDay, null, Entries(days, x.Learner.Id)))],
            Policy);
        return (first, days, result);
    }

    /// <summary>A day without a mark counts as present, so a day still being marked must stay out of the count.</summary>
    private static bool IsFinished(ClassDay day, List<(Learner Learner, DateOnly FirstDay)> register) =>
        day.NoClassReason is null && register.All(x => x.FirstDay > day.Date || day.Marks.ContainsKey(x.Learner.Id));

    private static List<AttendanceEntry> Entries(List<ClassDay> days, string learnerId) =>
    [
        .. days.Where(d => d.Marks.TryGetValue(learnerId, out Mark mark) && mark != Mark.Present)
            .Select(d => new AttendanceEntry(d.Date, d.Marks[learnerId] == Mark.Absent ? AttendanceMark.Absent : AttendanceMark.Tardy)),
    ];

    private static DrawnForm Draw(DemoState state, string month)
    {
        (DateOnly first, List<ClassDay> days, AttendanceResult result) = Count(state, month);
        MonthlyAttendance counted = result.Month ?? throw new InvalidOperationException(string.Join(' ', result.Problems));
        FormData PerDay(Func<DayAttendance, decimal> pick) => FormData.List(counted.Days.Select(d => FormData.Number(pick(d))));
        FormData data = FormData.Object(
            ("school", FormData.Text(state.School.Name)),
            ("section", FormData.Text($"{state.Section.GradeLevel} {state.Section.Name}")),
            ("schoolYear", FormData.Text(state.Section.SchoolYear.ToString())),
            ("month", FormData.Text(Say.Month(first))),
            ("schoolDays", FormData.Number(counted.SchoolDays)),
            ("weekdays", FormData.List(days.Select(d => FormData.Text(Weekday(d.Date))))),
            ("dates", FormData.List(days.Select(d => FormData.Number(d.Date.Day)))),
            ("male", PerDay(d => d.Attendance.Male)),
            ("female", PerDay(d => d.Attendance.Female)),
            ("everyone", PerDay(d => d.Attendance.Total)),
            ("boys", Learners(state, days, counted, Sex.Male)),
            ("girls", Learners(state, days, counted, Sex.Female)));
        return FormDrawer.Draw(Layout(), data);
    }

    private static FormList Learners(DemoState state, List<ClassDay> days, MonthlyAttendance counted, Sex sex) =>
        FormData.List(counted.Learners.Where(l => l.Sex == sex).Select(l => FormData.Object(
            ("name", FormData.Text(Say.FullName(state.Learners.First(x => x.Id == l.LearnerId)))),
            ("marks", FormData.List(days.Select(d => FormData.Text(Letter(d, l.LearnerId))))),
            ("absent", FormData.Number(l.DaysAbsent)),
            ("late", FormData.Number(l.DaysTardy)),
            ("present", FormData.Number(l.DaysPresent)))));

    private static FormLayout Layout()
    {
        using Stream file = typeof(AttendanceMonths).Assembly.GetManifestResourceStream(LayoutFile)
            ?? throw new InvalidOperationException($"{LayoutFile} is not in the build.");
        using StreamReader reader = new(file);
        return FormLayout.Parse(reader.ReadToEnd());
    }

    private static SheetRow Row(SheetModel sheet, int number, int columns)
    {
        RowModel? row = sheet.Rows.FirstOrDefault(r => r.Number == number);
        List<SheetCell> cells = [];
        for (int column = 1; column <= columns; column++)
        {
            CellAddress at = new(column, number);
            if (sheet.IsCoveredByMerge(at))
            {
                continue;
            }

            CellModel? cell = row?.Cells.FirstOrDefault(c => c.At == at);
            CellRange? merge = sheet.MergeStartingAt(at);
            CellStyle style = cell?.Style ?? CellStyle.Plain;
            cells.Add(new SheetCell(
                cell?.DisplayText ?? "",
                merge?.Columns ?? 1,
                merge?.Rows ?? 1,
                style.Bold == true,
                style.Horizontal ?? HorizontalAlignment.Left,
                style.Border is not null and not BorderLine.None,
                style.Fill,
                style.FontSize));
        }

        return new SheetRow(row?.Height, cells);
    }

    private static bool SameMonth(DateOnly date, DateOnly first) => date.Year == first.Year && date.Month == first.Month;

    private static string Letter(ClassDay day, string learnerId) =>
        !day.Marks.TryGetValue(learnerId, out Mark mark) ? "" : mark == Mark.Absent ? "x" : mark == Mark.Late ? "L" : "";

    private static string Weekday(DateOnly date) => date.DayOfWeek == DayOfWeek.Thursday ? "Th" : date.DayOfWeek.ToString()[..1];
}
