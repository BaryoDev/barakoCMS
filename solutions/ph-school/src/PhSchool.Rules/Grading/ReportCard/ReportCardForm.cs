using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading.ReportCard;

/// <summary>
/// Draws a report card on one A4 page with the forms engine. Text that is too long for the page wraps, then gets
/// smaller, then goes on to a second sheet.
/// </summary>
public static class ReportCardForm
{
    public static FormLayout NumericalLayout { get; } = FormLayout.Parse(ReportCardLayouts.Numerical);

    public static FormLayout DescriptiveLayout { get; } = FormLayout.Parse(ReportCardLayouts.Descriptive);

    public static DrawnForm Draw(ReportCard card) =>
        CardFitting.Fit(
            FormDrawer.Draw(card.IsDescriptive ? DescriptiveLayout : NumericalLayout, Data(card)),
            card.IsDescriptive ? ReportCardLayouts.DescriptiveLongTexts : ReportCardLayouts.NumericalLongTexts,
            $"{FullName(card.Learner)}, LRN {card.Learner.Lrn}, {card.Section.GradeLevel}, {card.Section.Name}, "
                + $"school year {card.Section.SchoolYear}, through Term {card.ThroughTerm}");

    public static FormData Data(ReportCard card)
    {
        bool kindergarten = card.Section.GradeLevel.Value == 0;
        bool yearEnd = card.ThroughTerm == TermsOnTheCard;
        return FormData.Object(
            ("reportName", FormData.Text(card.ReportName)),
            ("school", FormData.Text(card.School.Name)),
            ("schoolYear", FormData.Text(card.Section.SchoolYear.ToString())),
            ("throughTerm", FormData.Number(card.ThroughTerm)),
            ("learner", FormData.Text(FullName(card.Learner))),
            ("lrn", FormData.Text(card.Learner.Lrn)),
            ("sex", FormData.Text(card.Learner.Sex.ToString())),
            ("gradeAndSection", FormData.Text($"{card.Section.GradeLevel}, {card.Section.Name}")),
            ("areaHeading", FormData.Text(kindergarten ? "Developmental domain" : "Learning area")),
            ("descriptorHeading", FormData.Text(yearEnd ? "Descriptor of the final grade" : "Descriptor of the latest term")),
            ("rows", FormData.List(card.Rows.Select(Row))),
            ("generalAverage", Printed(card.GeneralAverage)),
            ("attendance", Attendance(card.Attendance)),
            ("remark", FormData.Text(card.Remark)),
            ("notes", FormData.Text(Notes(card.Notes))),
            ("comment", FormData.Text(card.Comment)),
            ("legend", FormData.Text(card.Legend)),
            ("adviser", FormData.Text(card.Section.AdviserName)),
            ("schoolHead", FormData.Text(card.SchoolHeadName)));
    }

    /// <summary>The layout has a column for each of three terms.</summary>
    private const int TermsOnTheCard = 3;

    private static FormObject Row(CardRow row) => FormData.Object(
        ("area", FormData.Text(row.Area)),
        ("terms", FormData.List(row.Terms.Select(Printed))),
        ("final", Printed(row.Final)),
        ("descriptor", FormData.Text(row.Descriptor)),
        ("remark", FormData.Text(row.Remark)));

    /// <summary>A grade goes into the workbook as a number, and a rating or a blank as it is.</summary>
    private static FormData Printed(string value) =>
        int.TryParse(value, out int grade) ? FormData.Number(grade) : FormData.Text(value);

    private static FormObject Attendance(IReadOnlyList<TermAttendance> terms)
    {
        FormList Line(Func<TermAttendance, decimal?> read)
        {
            List<decimal?> values = [.. Enumerable.Range(1, TermsOnTheCard)
                .Select(term => terms.FirstOrDefault(t => t.Term == term) is TermAttendance found ? read(found) : null)];
            decimal? year = values.TrueForAll(value => value is not null) ? values.Sum() : null;
            return FormData.List(values.Append(year).Select(FormData.Number));
        }

        return FormData.Object(
            ("classDays", Line(term => term.ClassDays)),
            ("present", Line(term => term.Present)),
            ("absent", Line(term => term.Absent)),
            ("late", Line(term => term.Late)));
    }

    private static string Notes(IReadOnlyList<string> notes) => notes.Count == 0 ? "none" : string.Join("\n", notes);

    private static string FullName(Learner learner) => string.Join(
        " ",
        new[] { learner.LastName + ",", learner.FirstName, learner.NameExtension, learner.MiddleName }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
}
