using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Demo;

/// <summary>The forms nobody here has an official blank for, drawn in the school's own layout.</summary>
internal static class SchoolForms
{
    private const string NotAsked = "This page does not ask for these when a learner enrols.";
    private const string NoneInTheSample = "The made-up school has none of these.";
    private const string ByHand = "They are written by hand.";

    private static readonly EmptyPart SchoolFacts = new("School ID, region, division, district and school head", NoneInTheSample);

    private static readonly SchoolForm[] Forms =
    [
        new("SF1", "School register", false, SchoolFormValues.Register,
        [
            new("Address, parents, guardian and contact number", NotAsked),
            new("Mother tongue, ethnic group, religion and learning modality", NotAsked),
            new("Learners at the end of the school year", "They are counted when the year ends."),
            new("Remarks", "They are for transfers and special cases. This page keeps none."),
            SchoolFacts,
        ]),
        new("SF2", "Daily attendance report", true, SchoolFormValues.Attendance,
        [
            new("Days without a total", "There were no classes, the marks are not finished, or the day is still to come. A blank box on a day with a total means present."),
            new("Half boxes for late learners", "The form wants half of the box shaded. Shade it by hand."),
            new("Absent for 5 days in a row", "We do not know if days of the month before count too."),
            new("Transferred in", "This page does not ask where a learner came from."),
            SchoolFacts,
        ]),
        new("SF3", "Books issued and returned", false, SchoolFormValues.Books,
        [
            new("Dates of return", "No book is back yet."),
            new("Books 4 to 10", "The made-up class has three books."),
            SchoolFacts,
        ]),
        new("SF4", "Monthly movement and attendance", true, SchoolFormValues.Movement,
        [
            new("The other sections and grade levels", "The made-up school has one class only."),
            new("Transferred in", "This page does not ask where a learner came from."),
            SchoolFacts,
        ]),
        new("SF7", "School personnel", false, SchoolFormValues.Personnel,
        [
            new("Positions paid by the government", NoneInTheSample),
            new("Fund source, appointment, degree, major and minor of each teacher", "Nobody made these up."),
            new("Remarks and signatures", ByHand),
            SchoolFacts,
        ]),
    ];

    public static SchoolFormChoice[] Choices() => [.. Forms.Select(form => new SchoolFormChoice(form.Code, form.Name, form.IsMonthly))];

    public static SchoolFormView View(DemoState state, string code, string month)
    {
        SchoolForm form = Of(code);
        FormValues values = form.Values(state, month);
        DrawnForm drawn = Draw(form, values);
        string about = form.IsMonthly ? month : state.Section.Name;
        return new SchoolFormView(form.Code, SheetViews.All(drawn), $"{form.Code}-school-layout-{about}.xlsx", values.Notes, form.StaysEmpty, drawn.Layout.Open);
    }

    public static string Workbook(DemoState state, string code, string month)
    {
        SchoolForm form = Of(code);
        return Convert.ToBase64String(XlsxWriter.Write(Draw(form, form.Values(state, month)).Workbook));
    }

    private static SchoolForm Of(string code) => Forms.First(form => form.Code == code);

    private static DrawnForm Draw(SchoolForm form, FormValues values) => FormDrawer.DrawAndReportTheRest(form.Layout, values.Data);

    private sealed record SchoolForm(string Code, string Name, bool IsMonthly, Func<DemoState, string, FormValues> Values, IReadOnlyList<EmptyPart> StaysEmpty)
    {
        private readonly Lazy<FormLayout> _layout = new(() => FormLayout.Parse(Resources.Text($"layout-{Code.ToLowerInvariant()}.json")));

        public FormLayout Layout => _layout.Value;
    }
}
