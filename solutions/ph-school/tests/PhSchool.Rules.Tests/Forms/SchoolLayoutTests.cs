using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>
/// The school's own layouts for forms whose official blank for Kindergarten to Grade 10 nobody has seen. What stands
/// in which cell is pinned as for the official blanks, and the lists are written again in the same way.
/// </summary>
public sealed class SchoolLayoutTests
{
    private const string OwnLayout = "The school's own layout, not the official DepEd form. DepEd has not checked it.";

    private static readonly Dictionary<string, FormObject> Samples = new()
    {
        ["sf1"] = SampleSchoolData.Sf1(),
        ["sf2"] = SampleSchoolData.Sf2(),
        ["sf3"] = SampleSchoolData.Sf3(),
        ["sf4"] = SampleSchoolData.Sf4(),
        ["sf7"] = SampleSchoolData.Sf7(),
    };

    public static TheoryData<string> Names => [.. Samples.Keys];

    [Fact]
    public void Every_layout_in_the_folder_is_tested() =>
        Directory.GetFiles(BlankMapFiles.LayoutFolder, "*.json").Select(Path.GetFileNameWithoutExtension).Should().BeEquivalentTo(Samples.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Each_page_says_that_it_is_not_the_official_form_and_the_layout_says_what_is_open(string name)
    {
        FormLayout layout = Layout(name);

        layout.ComparedWithOfficialBlank.Should().BeFalse();
        layout.Source.Status.Should().Be(RuleStatus.Assumption);
        layout.Open.Should().NotBeEmpty();
        layout.Title.Should().Contain("not the official");
        layout.Sheets.Should().NotBeEmpty();
        layout.Sheets.Should().OnlyContain(sheet => sheet.Cells.Any(cell => cell.Text == OwnLayout && cell.On == PagePart.Every));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_full_page_of_values_has_a_place_for_each_and_every_value_fits(string name) =>
        FormDrawer.DrawAndReportTheRest(Layout(name), Samples[name]).Problems.Should().BeEmpty();

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_value_comes_out_in_the_cell_that_was_checked_against_its_heading(string name)
    {
        IReadOnlyList<(string Place, string Binding)> lines = Pins.Of(Layout(name), Samples[name]);
        WorkbookContents drawn = WorkbookContents.Read(XlsxWriter.Write(FormDrawer.Draw(Layout(name), Samples[name]).Workbook));
        HashSet<(string, CellAddress)> values = [.. FormDrawer.Draw(Layout(name), Samples[name]).BoundCells.Select(cell => (cell.Sheet, cell.DrawnAt))];
        string[] found = [.. lines.Select(line => $"{line.Place}\t{line.Binding}\t{Pins.Label(drawn, line.Place, (sheet, at) => values.Contains((sheet, at)))}")];
        string file = Path.Combine(BlankMapFiles.PinFolder, name + "-school.tsv");
        if (Environment.GetEnvironmentVariable("PHSCHOOL_WRITE_PINS") == "1")
        {
            File.WriteAllLines(file, found);
        }

        found.Should().NotBeEmpty();
        found.Should().Equal(File.ReadAllLines(file));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_full_page_fits_on_its_paper(string name)
    {
        foreach (SheetModel sheet in FormDrawer.Draw(Layout(name), Samples[name]).Workbook.Sheets)
        {
            // A character is 7 dots wide at 96 dots to the inch. The sheet is made smaller until it fits the width.
            (double across, double down) = sheet.Page.Orientation == PageOrientation.Landscape ? (13, 8.5) : (8.5, 13.0);
            double wide = sheet.Columns.Sum(column => (column.To - column.From + 1) * column.Width) * 7 / 96;
            double scale = Math.Min(1, (across - sheet.Page.Margins.Left - sheet.Page.Margins.Right) / wide);

            sheet.Page.Paper.Should().Be(PaperSize.Folio);
            sheet.PageBreaksAfterRows.Should().BeEmpty();
            (sheet.Rows.Sum(row => row.Height ?? sheet.DefaultRowHeight!.Value) / 72 * scale).Should().BeLessThan(down - sheet.Page.Margins.Top - sheet.Page.Margins.Bottom);
            scale.Should().BeGreaterThan(0.7);
        }
    }

    [Fact]
    public void A_larger_class_goes_on_to_a_second_page_and_the_totals_come_once()
    {
        DrawnForm form = FormDrawer.DrawAndReportTheRest(Layout("sf1"), SampleSchoolData.Sf1(14, 5));

        form.Problems.Should().BeEmpty();
        form.Workbook.Sheets.Single().PageBreaksAfterRows.Should().ContainSingle();
        form.BoundCells.Where(cell => cell.Content is TextContent { Value: "999900000013" }).Should().ContainSingle(cell => cell.Page == 2);
        form.BoundCells.Where(cell => cell.Content is TextContent { Value: "999900000501" }).Should().ContainSingle(cell => cell.Page == 1);
        form.Workbook.Sheets.Single().Rows.SelectMany(row => row.Cells).Where(cell => cell.DisplayText == "Combined").Should().ContainSingle();
        form.Workbook.Sheets.Single().Rows.SelectMany(row => row.Cells).Where(cell => cell.DisplayText == OwnLayout).Should().HaveCount(2);
    }

    [Fact]
    public void What_the_form_has_no_row_or_no_box_for_is_reported()
    {
        FormObject data = FormData.Object([.. SampleSchoolData.Sf7().Fields.Select(field => (field.Key, field.Value)), ("semester", FormData.Text("First"))]);
        FormList items = (FormList)data.Fields["teachingItems"];
        FormObject longer = FormData.Object([.. data.Fields.Select(field => (field.Key, field.Key == "teachingItems" ? FormData.List([.. items.Items, items.Items[0]]) : field.Value))]);

        FormDrawer.DrawAndReportTheRest(Layout("sf7"), longer).Problems.Select(problem => (problem.Kind, problem.Path)).Should()
            .BeEquivalentTo([(DrawProblemKind.TooManyItems, "teachingItems"), (DrawProblemKind.NoBox, "semester")]);
    }

    /// <summary>So that only a map is needed when the official blank arrives.</summary>
    [Theory]
    [InlineData("sf1", "boys.*.motherTongue boys.*.ethnicGroup boys.*.learningModality girls.*.motherTongue girls.*.ethnicGroup girls.*.learningModality registered.schoolYearBegins.male registered.schoolYearBegins.female registered.schoolYearBegins.total registered.schoolYearEnds.male registered.schoolYearEnds.female registered.schoolYearEnds.total schoolYearBegins schoolYearEnds")]
    [InlineData("sf2", "")]
    [InlineData("sf3", "")]
    [InlineData("sf7", "personnel.*.assignments.*.subject personnel.*.assignments.*.sections personnel.*.assignments.*.days personnel.*.assignments.*.from personnel.*.assignments.*.to personnel.*.assignments.*.minutesPerWeek")]
    public void A_value_has_the_name_it_has_on_the_official_senior_high_school_form(string name, string only)
    {
        string[] own = [.. Paths(Layout(name).Sheets.Select(sheet => (sheet.Cells, sheet.Blocks)))];
        string[] official = [.. Paths(BlankMapFiles.Map(name + "-shs").Sheets.Select(sheet => (sheet.Cells, sheet.Blocks))), .. Paths(BlankMapFiles.Map(name + "-shs").Repeats.Select(repeat => (repeat.Cells, (IReadOnlyList<BlockLayout>)[])), "personnel.*.")];

        own.Should().NotBeEmpty();
        own.Except(official).Should().BeEquivalentTo(only.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static FormLayout Layout(string name) => FormLayout.Parse(File.ReadAllText(Path.Combine(BlankMapFiles.LayoutFolder, name + ".json")));

    private static IEnumerable<string> Paths(IEnumerable<(IReadOnlyList<CellLayout> Cells, IReadOnlyList<BlockLayout> Blocks)> sheets, string under = "")
    {
        static IEnumerable<string> Of(CellLayout cell) => cell.Bind is not null ? [cell.Bind] : (cell.Template ?? "").Split('{').Skip(1).Select(part => part.Split('}')[0]);
        return sheets.SelectMany(sheet => sheet.Cells.SelectMany(Of).Select(path => under + path)
                .Concat(sheet.Blocks.SelectMany(block => block.Cells.SelectMany(Of).Where(path => path[0] != '#').Select(path => $"{block.List}.*.{path}"))))
            .Where(path => !path.Contains('#'))
            .Select(path => string.Join('.', path.Split('.').Select(step => step.All(char.IsAsciiDigit) ? "*" : step))).Distinct();
    }
}
